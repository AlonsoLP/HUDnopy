// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Web/js/ops-immersion.js
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Logbook, timed macros, vision scanning, trophies heatmap, multi-CMDR, field notes, GalNet player, soundboard, and cheatsheet.
// -----------------------------------------------------------------------------

import { state } from './state.js';
import { copyWebQuickText, downloadWebApiFile, fetchWithTimeout, formatCount, postWebJson, renderTableRows, safeReadJson, showToast, syncWebQuickToolsBadge } from './utils.js';
import { renderWebGalaxyHeatmap } from './avionics-maps.js';

import { confirmTwoTapReset } from './ops-tactical.js';
import { countTableBodyRows, getActiveSubTab, selectSubTab, setSubTabBadge } from './subtabs.js';

const _opsInFlight = new Set();
let _cheatsheetTimer = null;
let _cheatsheetAbort = null;
let _cheatsheetSeq = 0;
let _bindsTrainerTimer = null;
let _bindsTrainerAbort = null;
let _bindsTrainerSeq = 0;

if (typeof window !== 'undefined') {
  window.addEventListener('pagehide', () => {
    if (_cheatsheetTimer) { clearTimeout(_cheatsheetTimer); _cheatsheetTimer = null; }
    if (_cheatsheetAbort) {
      try { _cheatsheetAbort.abort(); } catch { }
      _cheatsheetAbort = null;
    }
    if (_bindsTrainerTimer) { clearTimeout(_bindsTrainerTimer); _bindsTrainerTimer = null; }
    if (_bindsTrainerAbort) {
      try { _bindsTrainerAbort.abort(); } catch { }
      _bindsTrainerAbort = null;
    }
  });
}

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
    const data = await postWebJson('/api/logbook/generate', { scope, useAi: !!useAi }, { silent: true });
    if (statusEl) {
      statusEl.textContent = data?.message || (data?.success ? 'OK' : 'Error');
    }
    if (data?.success) {
      showToast(`✓ ${data.entry?.title || data.message || 'Logbook'}`);
      if (data.entry) {
        const preview = document.getElementById('webLogbookPreview');
        if (preview) preview.value = data.entry.markdown || '';
      }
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

export function copyWebLogbookFormat(kind) {
  const entry = getSelectedWebLogbookEntry();
  if (!entry) return;
  const text = kind === 'inara' ? (entry.inaraBbCode ?? entry.InaraBbCode ?? '') : (entry.markdown ?? entry.Markdown ?? '');
  if (!text) return;
  copyWebQuickText(text, kind === 'inara' ? '✓ Inara BBCode copied' : '✓ Markdown copied');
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
    const data = await postWebJson('/api/logbook/delete', { id: entry.id ?? entry.Id });
    if (data?.success) showToast(state.operationsTranslations?.webLogbookRemovedToast || '🗑 Logbook entry removed');
  } catch { /* ignore */ }
}

export async function runWebTimedMacroSteps(steps) {
  if (!steps) return;
  const cmd = steps.includes(',') && !steps.startsWith('Seq:') && !steps.startsWith('Macro:')
    ? `Seq:${steps}`
    : steps;
  try {
    const res = await fetchWithTimeout(`/api/command/${encodeURIComponent(cmd)}`, { method: 'POST', credentials: 'same-origin' }, 15000);
    const data = await safeReadJson(res);
    if (!data) {
      if (!res.ok) showToast(`⚠ HTTP ${res.status}`);
      return;
    }
    const ok = res.ok && data.success !== false && data.ok !== false;
    showToast(data.message ? (ok ? `✓ ${data.message}` : `⚠ ${data.message}`) : (ok ? 'OK' : `⚠ HTTP ${res.status}`));
  } catch (err) {
    showToast(`⚠ ${err?.message || err}`);
  }
}

export async function cancelWebTimedMacro() {
  try {
    const data = await postWebJson('/api/macro/cancel', {});
    if ((data?.success || data?.ok) && data?.cancelled !== false) showToast(state.operationsTranslations?.webMacroStoppedToast || '⏹ Macro stopped');
  } catch { /* ignore */ }
}

function appendWebMacroStep(token) {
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
    showToast(state.operationsTranslations?.webMacroTriggerStepsRequiredToast || '⚠ Trigger & steps required');
    return;
  }
  try {
    const data = await postWebJson('/api/voice-macros', { action: 'add', triggerPhrase, steps, spokenConfirmation }, { silent: true });
    if (data?.success) {
      document.getElementById('webMacroTriggerInput').value = '';
      document.getElementById('webMacroStepsInput').value = '';
      document.getElementById('webMacroConfirmInput').value = '';
      showToast(`✓ ${state.operationsTranslations?.webMacroSavedMsg || 'Saved'}`);
    } else {
      showToast(`⚠ ${data?.message || state.operationsTranslations?.webMacroSaveError || 'Error saving macro'}`);
    }
  } catch (err) {
    showToast(`⚠ ${err?.message || err}`);
  }
}

export async function deleteWebTimedMacro(index) {
  try {
    const data = await postWebJson('/api/voice-macros', { action: 'delete', index: Number(index) }, { silent: true });
    showToast(data?.success ? (state.operationsTranslations?.webMacroRemoved || '🗑 Macro removed') : `⚠ ${data?.message || state.operationsTranslations?.webMacroDeleteError || 'Error deleting macro'}`);
  } catch { /* ignore */ }
}

export async function resetWebTimedMacros() {
  if (!confirmTwoTapReset('web-macros', state.dashboardTranslations?.sessionResetConfirm)) return;
  try {
    const data = await postWebJson('/api/voice-macros', { action: 'reset' });
    if (data?.success) showToast(state.operationsTranslations?.webMacrosResetToast || '↺ Macros reset');
  } catch { /* ignore */ }
}

export async function scanWebMissionBoard() {
  selectSubTab('act-ai', 'vision');
  const btn = document.getElementById('btnWebScanMissionBoard');
  if (btn) btn.disabled = true;
  try {
    const data = await postWebJson('/api/vision/mission-board', {}, { silent: true });
    if (data?.ok) {
      renderWebVisionCards(data.result || null, state.lastPayload?.pioneerFinds || null);
      showToast(`🎯 ${data.summary || state.operationsTranslations?.webMissionBoardScanned || 'Mission Board scanned'}`);
    } else {
      showToast(`⚠ ${data?.summary || state.operationsTranslations?.webScanFailed || 'Scan failed'}`);
    }
  } catch (err) {
    showToast(`⚠ ${String(err)}`);
  } finally {
    if (btn) btn.disabled = false;
  }
}

export async function scanWebPioneerShop() {
  selectSubTab('act-ai', 'vision');
  const btn = document.getElementById('btnWebScanPioneer');
  if (btn) btn.disabled = true;
  try {
    const data = await postWebJson('/api/vision/pioneer', {}, { silent: true });
    if (data?.ok) {
      const latest = data.result || null;
      const items = latest?.items || latest?.Items || state.lastPayload?.pioneerFinds?.items || [];
      renderWebVisionCards(state.lastPayload?.missionBoardScan || null, { lastScan: latest, items });
      showToast(`🛒 ${data.summary || state.operationsTranslations?.webPioneerBartenderScanned || 'Pioneer / Bartender scanned'}`);
    } else {
      showToast(`⚠ ${data?.summary || state.operationsTranslations?.webScanFailed || 'Scan failed'}`);
    }
  } catch (err) {
    showToast(`⚠ ${String(err)}`);
  } finally {
    if (btn) btn.disabled = false;
  }
}

export function copyWebPioneerFind(el) {
  const text = el?.dataset?.findText || '';
  if (!text) return;
  copyWebQuickText(text, `📋 ${text.slice(0, 64)}`);
}

export async function shareWebPioneerDiscord(el) {
  const itemId = el?.dataset?.findId || '';
  if (!itemId) return;
  try {
    const data = await postWebJson('/api/vision/pioneer-share', { itemId }, { silent: true });
    showToast(data?.ok ? `📣 ${data.message || state.operationsTranslations?.webSentToDiscord || 'Sent to Discord'}` : `⚠ ${data?.message || state.operationsTranslations?.webDiscordDisabled || 'Discord disabled'}`);
  } catch (err) {
    showToast(`⚠ ${String(err)}`);
  }
}

export async function clearWebPioneerFinds() {
  try {
    const res = await postWebJson('/api/vision/pioneer-clear', {});
    if (res?.ok) {
      if (state.lastPayload) state.lastPayload.pioneerFinds = { lastScan: null, items: [] };
      renderWebVisionCards(state.lastPayload?.missionBoardScan || null, { lastScan: null, items: [] });
    }
  } catch (err) {
    showToast(`⚠ ${String(err)}`);
  }
}

export function renderWebVisionCards(missionScan, pioneerFinds) {
  const missionCard = document.getElementById('webMissionBoardScanCard');
  const missionSummaryEl = document.getElementById('webMissionBoardSummary');
  const missionBody = document.getElementById('webMissionBoardBody');
  if (missionCard && missionBody && missionSummaryEl) {
    const missions = missionScan?.Missions || missionScan?.missions || [];
    const summary = missionScan?.Summary || missionScan?.summary || '';
    if (!missionScan || (!summary && missions.length === 0)) {
      delete missionBody.dataset.sig;
      missionCard.hidden = false;
      missionSummaryEl.textContent = '';
      missionBody.replaceChildren();
    } else {
      missionCard.hidden = false;
      const mSig = `${summary}|` + missions.map(m => `${m.Faction || m.faction || ''}:${m.Title || m.title || ''}:${m.RewardCredits ?? m.rewardCredits ?? 0}:${m.IsWishlistMaterialMatch ?? m.isWishlistMaterialMatch ? 1 : 0}:${m.IsValidMassacreStack ?? m.isValidMassacreStack ? 1 : 0}:${m.OverlapsActiveMassacre ?? m.overlapsActiveMassacre ? 1 : 0}`).join('|');
      if (missionBody.dataset.sig !== mSig) {
        missionBody.dataset.sig = mSig;
        missionSummaryEl.textContent = summary;
        missionBody.replaceChildren();
        for (const m of missions) {
          const tr = document.createElement('tr');
          const tdBadge = document.createElement('td');
          const span = document.createElement('span');
          const wishlist = m.IsWishlistMaterialMatch ?? m.isWishlistMaterialMatch;
          const validStack = m.IsValidMassacreStack ?? m.isValidMassacreStack;
          const overlap = m.OverlapsActiveMassacre ?? m.overlapsActiveMassacre;
          const bgs = m.IsWatchedBgsFaction ?? m.isWatchedBgsFaction;
          span.className = overlap
            ? 'vision-badge vision-badge-warn'
            : (wishlist || validStack ? 'vision-badge vision-badge-ok' : (bgs ? 'vision-badge vision-badge-bgs' : 'vision-badge'));
          const tags = [];
          if (wishlist) tags.push('MATS');
          if (validStack) tags.push('STACK OK');
          if (overlap) tags.push('OVERLAP');
          if (bgs) tags.push('BGS');
          span.textContent = tags.length ? tags.join(' · ') : 'STD';
          tdBadge.appendChild(span);

          const tdFac = document.createElement('td');
          tdFac.textContent = m.Faction || m.faction || '—';
          const tdTitle = document.createElement('td');
          tdTitle.textContent = m.Title || m.title || '—';
          const tdMats = document.createElement('td');
          tdMats.textContent = m.EngineeringMaterials || m.engineeringMaterials || '—';
          const tdCr = document.createElement('td');
          const cr = Number(m.RewardCredits ?? m.rewardCredits ?? 0);
          tdCr.textContent = cr > 0 ? `${formatCount(cr)} CR` : '—';
          const tdDist = document.createElement('td');
          const dist = Number(m.DistanceLy ?? m.distanceLy ?? 0);
          tdDist.textContent = dist > 0 ? `${dist.toFixed(1)} Ly` : '—';

          tr.append(tdBadge, tdFac, tdTitle, tdMats, tdCr, tdDist);
          missionBody.appendChild(tr);
        }
      }
    }
  }

  const pioneerCard = document.getElementById('webPioneerFindsCard');
  const pioneerSummaryEl = document.getElementById('webPioneerSummary');
  const pioneerBody = document.getElementById('webPioneerFindsBody');
  if (pioneerCard && pioneerBody && pioneerSummaryEl) {
    const items = pioneerFinds?.items || pioneerFinds?.Items || [];
    const lastScan = pioneerFinds?.lastScan || pioneerFinds?.LastScan || null;
    if (!lastScan && items.length === 0) {
      delete pioneerBody.dataset.sig;
      pioneerCard.hidden = false;
      pioneerSummaryEl.textContent = '';
      pioneerBody.replaceChildren();
    } else {
      pioneerCard.hidden = false;
      const sumTxt = lastScan?.Summary || lastScan?.summary || `${items.length} item(s)`;
      const pSig = `${sumTxt}|` + items.map(it => `${it.Id || it.id || ''}:${it.ItemName || it.itemName || ''}:${it.Grade ?? it.grade ?? 0}:${it.PriceCredits ?? it.priceCredits ?? 0}`).join('|');
      if (pioneerBody.dataset.sig !== pSig) {
        pioneerBody.dataset.sig = pSig;
        pioneerSummaryEl.textContent = sumTxt;
        pioneerBody.replaceChildren();
        for (const item of items) {
          const tr = document.createElement('tr');
          const id = item.Id || item.id || '';
          const grade = Number(item.Grade ?? item.grade ?? 0);
          const name = item.ItemName || item.itemName || '—';
          const mods = item.Modifications || item.modifications || '';
          const price = Number(item.PriceCredits ?? item.priceCredits ?? 0);
          const sys = item.StarSystem || item.starSystem || '';
          const stn = item.StationName || item.stationName || '';
          const loc = stn ? `${sys} · ${stn}` : sys;
          const shareText = `[${stn ? `${sys} — ${stn}` : sys}] ${grade > 0 ? `G${grade} ` : ''}${name}${mods ? ` (${mods})` : ''}${price > 0 ? ` · ${formatCount(price)} CR` : ''} · Spotted via HUDnopy`;

          const tdGrade = document.createElement('td');
          tdGrade.textContent = grade > 0 ? `G${grade}` : '—';
          const tdName = document.createElement('td');
          tdName.textContent = name;
          const tdMods = document.createElement('td');
          tdMods.textContent = mods || '—';
          const tdPrice = document.createElement('td');
          tdPrice.textContent = price > 0 ? `${formatCount(price)} CR` : '—';
          const tdLoc = document.createElement('td');
          tdLoc.textContent = loc || '—';

          const tdAct = document.createElement('td');
          tdAct.className = 'bookmark-actions-cell';
          const btnCopy = document.createElement('button');
          btnCopy.type = 'button';
          btnCopy.className = 'hud-mini-btn';
          btnCopy.style.minHeight = '38px';
          btnCopy.dataset.action = 'copy-pioneer-find';
          btnCopy.dataset.findText = shareText;
          btnCopy.textContent = '📋';

          const btnDiscord = document.createElement('button');
          btnDiscord.type = 'button';
          btnDiscord.className = 'hud-mini-btn';
          btnDiscord.style.minHeight = '38px';
          btnDiscord.dataset.action = 'share-pioneer-discord';
          btnDiscord.dataset.findId = id;
          btnDiscord.textContent = '📣';

          tdAct.append(btnCopy, btnDiscord);
          tr.append(tdGrade, tdName, tdMods, tdPrice, tdLoc, tdAct);
          pioneerBody.appendChild(tr);
        }
      }
    }
  }
  setSubTabBadge('act-ai', 'vision',
    countTableBodyRows('webMissionBoardBody') + countTableBodyRows('webPioneerFindsBody'));
}

let _trophiesBusy = false;

export async function analyzeWebTrophies() {
  if (_trophiesBusy) return;
  selectSubTab('act-journal', 'trophies');
  const btn = document.getElementById('btnWebAnalyzeTrophies');
  const card = document.getElementById('webCareerTrophiesCard');
  _trophiesBusy = true;
  if (btn) btn.disabled = true;
  try {
    const resp = await fetchWithTimeout('/api/career/trophies', {}, 60000);
    if (resp.status === 401) { location.replace('/login'); return; }
    const data = await safeReadJson(resp);
    if (!resp.ok || !data) throw new Error((data && data.message) || `HTTP ${resp.status}`);
    const snap = data?.trophies;
    if (card && snap) {
      card.hidden = false;
      const list = snap.trophies || snap.Trophies || [];
      renderTableRows('webCareerTrophiesBody', list, [
        t => t.title || t.Title || '',
        t => t.valueDisplay || t.ValueDisplay || '',
        t => t.locationDisplay || t.LocationDisplay || '',
        t => t.dateDisplay || t.DateDisplay || '—'
      ], '—');
      renderWebGalaxyHeatmap(snap);
      setSubTabBadge('act-journal', 'trophies', countTableBodyRows('webCareerTrophiesBody'));
      showToast(`🏆 ${list.length} records · ${(snap.heatmapCells || snap.HeatmapCells || []).length} sectors`);
    }
  } catch (err) {
    showToast(`⚠ ${String(err)}`);
  } finally {
    _trophiesBusy = false;
    if (btn) btn.disabled = false;
  }
}

export async function scanWebCommanders() {
  try {
    const res = await postWebJson('/api/commanders/scan', {});
    if (res?.ok) showToast(`👥 ${res.commanderProfiles?.SummaryText || res.commanderProfiles?.summaryText || 'Scanned'}`);
  } catch (err) { showToast(`⚠ ${String(err)}`); }
}

export async function switchWebCommander(fid) {
  if (!fid) return;
  try {
    const res = await postWebJson('/api/commanders/switch', { fid }, { silent: true });
    showToast(`${res?.ok ? '✓' : '⚠'} ${res?.message || fid}`);
  } catch (err) { showToast(`⚠ ${String(err)}`); }
}

export async function addWebFieldNote() {
  const inp = document.getElementById('webFieldNoteInput');
  const text = (inp?.value || '').trim();
  if (!text) return;
  try {
    const res = await postWebJson('/api/field-notes', { text }, { silent: true });
    if (res?.ok && inp) inp.value = '';
    showToast(`${res?.ok ? '📌' : '⚠'} ${res?.message || ''}`);
  } catch (err) { showToast(`⚠ ${String(err)}`); }
}

export async function deleteWebFieldNote(id) {
  if (!id) return;
  try {
    await postWebJson('/api/field-notes/delete', { id });
  } catch (err) { showToast(`⚠ ${String(err)}`); }
}

export async function controlWebGalnetPlayer(action) {
  try {
    const payload = action === 'play' ? { action, index: state.selectedGalnetIndex || 0 } : { action };
    const res = await postWebJson('/api/galnet/player', payload);
    if (res?.message) showToast(res.message);
  } catch (err) { showToast(`⚠ ${String(err)}`); }
}

export async function previewWebSoundboardCue(cueId) {
  try { await postWebJson('/api/audio/soundboard/preview', { cueId }); }
  catch (err) { showToast(`⚠ ${String(err)}`); }
}

export async function toggleWebSoundboard(enabled) {
  try { await postWebJson('/api/audio/soundboard/toggle', { enabled }); }
  catch (err) { showToast(`⚠ ${String(err)}`); }
}

export function refreshWebMaterialCheatsheet(debounceMs = 0) {
  if (_cheatsheetTimer) {
    clearTimeout(_cheatsheetTimer);
    _cheatsheetTimer = null;
  }
  const runFetch = async () => {
    const seq = ++_cheatsheetSeq;
    if (_cheatsheetAbort) {
      try { _cheatsheetAbort.abort(); } catch { }
    }
    const ac = typeof AbortController !== 'undefined' ? new AbortController() : null;
    _cheatsheetAbort = ac;
    const timer = ac ? setTimeout(() => ac.abort(), 15000) : null;
    try {
      const q = encodeURIComponent((document.getElementById('webCheatsheetSearch')?.value || '').trim());
      const cat = encodeURIComponent(document.getElementById('webCheatsheetCategory')?.value || 'all');
      const resp = await fetch(`/api/materials/cheatsheet?q=${q}&category=${cat}`, ac ? { signal: ac.signal } : undefined);
      if (resp.status === 401) { location.replace('/login'); return; }
      const data = await safeReadJson(resp);
      if (seq !== _cheatsheetSeq) return;
      if (!resp.ok) {
        showToast(`⚠ ${(data && data.message) || ('HTTP ' + resp.status)}`);
        return;
      }
      if (!data) return;
      const items = Array.isArray(data?.items) ? data.items : [];
      const body = document.getElementById('webCheatsheetBody');
      if (!body) return;
      body.replaceChildren();
      for (const item of items) {
        const tr = document.createElement('tr');
        const tdName = document.createElement('td'); tdName.textContent = item.displayName ?? item.DisplayName ?? '';
        const tdCat = document.createElement('td'); tdCat.textContent = item.category ?? item.Category ?? '';
        const tdMeth = document.createElement('td'); tdMeth.textContent = item.bestMethod ?? item.BestMethod ?? '';
        const tdSys = document.createElement('td');
        const sysName = item.referenceSystem ?? item.ReferenceSystem ?? '';
        const btn = document.createElement('button');
        btn.type = 'button';
        btn.className = 'deck-button';
        btn.style.minHeight = '38px';
        btn.style.padding = '4px 10px';
        btn.dataset.action = 'copy-cheatsheet-system';
        btn.dataset.arg = sysName;
        btn.textContent = `📋 ${sysName}`;
        tdSys.appendChild(btn);
        const tdTip = document.createElement('td'); tdTip.textContent = item.proTip ?? item.ProTip ?? '';
        tr.append(tdName, tdCat, tdMeth, tdSys, tdTip);
        body.appendChild(tr);
      }
      setSubTabBadge('inv-materials', 'farming', countTableBodyRows('webCheatsheetBody'));
    } catch (err) {
      if (seq === _cheatsheetSeq && err?.name !== 'AbortError')
        showToast(`⚠ ${err?.message || err}`);
    }
    finally {
      if (timer) clearTimeout(timer);
      if (_cheatsheetAbort === ac) _cheatsheetAbort = null;
    }
  };
  if (debounceMs > 0) {
    _cheatsheetTimer = setTimeout(runFetch, debounceMs);
  } else {
    void runFetch();
  }
}

export function copyWebCheatsheetSystem(systemName) {
  if (!systemName) return;
  copyWebQuickText(systemName);
}

export async function toggleWebStreamerPrivacy() {
  const res = await postWebJson('/api/privacy/streamer-mode', { toggle: true });
  if (res && res.ok) {
    const btn = document.getElementById('btnWebStreamerPrivacy');
    if (btn) {
      btn.classList.toggle('privacy-active', !!res.enabled);
      btn.setAttribute('aria-pressed', res.enabled ? 'true' : 'false');
    }
    syncWebQuickToolsBadge();
    const onMsg = (state.operationsTranslations && state.operationsTranslations.streamerPrivacyOnToast) || 'Streamer Privacy: ON';
    const offMsg = (state.operationsTranslations && state.operationsTranslations.streamerPrivacyOffToast) || 'Streamer Privacy: OFF';
    showToast(res.enabled ? `${onMsg} (${res.scope || 'global'})` : offMsg);
  }
}

export async function sendWebCommsPreset(el) {
  const presetId = (el?.dataset?.presetId || '').trim();
  if (!presetId) return;
  const res = await postWebJson('/api/comms/quick-reply', { presetId }, { silent: true });
  if (res) {
    if (res.commsHub && state.lastPayload) state.lastPayload.commsHub = res.commsHub;
    showToast(res.success ? `💬 ${res.message || presetId}` : `⚠ ${res.message || state.operationsTranslations?.webSendFailed || 'Send failed'}`);
  }
}

export async function sendWebCommsCustom() {
  const chEl = document.getElementById('webCommsChannel');
  const msgEl = document.getElementById('webCommsCustomMsg');
  const message = (msgEl?.value || '').trim();
  if (!message) return;
  const res = await postWebJson('/api/comms/quick-reply', {
    channel: chEl?.value || '/l',
    message
  }, { silent: true });
  if (res) {
    if (res.success && msgEl) msgEl.value = '';
    if (res.commsHub && state.lastPayload) state.lastPayload.commsHub = res.commsHub;
    showToast(res.success ? `💬 ${res.message || message}` : `⚠ ${res.message || state.operationsTranslations?.webSendFailed || 'Send failed'}`);
  }
}

export async function saveWebCommsPreset() {
  const chEl = document.getElementById('webCommsChannel');
  const msgEl = document.getElementById('webCommsCustomMsg');
  const message = (msgEl?.value || '').trim();
  if (!message) return;
  const res = await postWebJson('/api/comms/settings', {
    addPreset: {
      label: message.slice(0, 18),
      channel: chEl?.value || '/l',
      message
    }
  });
  if (res && res.success) {
    if (msgEl) msgEl.value = '';
    if (res.commsHub && state.lastPayload) state.lastPayload.commsHub = res.commsHub;
    showToast((state.operationsTranslations && state.operationsTranslations.commsPresetSavedToast) || 'Quick-reply button saved.');
    return true;
  }
  return false;
}

export async function updateWebCommsSettings(patch) {
  const res = await postWebJson('/api/comms/settings', patch || {});
  if (res && res.success && res.commsHub && state.lastPayload) {
    state.lastPayload.commsHub = res.commsHub;
    return true;
  }
  return false;
}

export async function generateWebDiscoveryCard() {
  const btn = document.getElementById('btnWebGenerateDiscoveryCard');
  if (btn) btn.disabled = true;
  try {
    const res = await postWebJson('/api/screenshots/discovery-card', {}, { silent: true });
    const card = res?.discoveryCard;
    if (res && res.success) {
      if (state.lastPayload) state.lastPayload.hasLatestDiscoveryCard = true;
      const openBtn = document.getElementById('btnWebOpenDiscoveryCard');
      if (openBtn) openBtn.hidden = false;
      showToast(card?.message || card?.Message || state.operationsTranslations?.webDiscoveryCardGenerated || 'Discovery Card generated!');
      return true;
    }
    if (res) {
      showToast(`⚠ ${card?.message || card?.Message || res.message || state.operationsTranslations?.webDiscoveryCardFailed || 'Discovery Card failed'}`);
    }
    return false;
  } finally {
    if (btn) btn.disabled = false;
  }
}

export function openWebDiscoveryCard() {
  window.open(`/api/screenshots/discovery-card/latest?t=${Date.now()}`, '_blank', 'noopener');
}

export async function controlWebCadetTutor(patch) {
  const res = await postWebJson('/api/cadet-tutor/control', patch || {});
  if (res && res.success && res.cadetTutor && state.lastPayload) {
    state.lastPayload.cadetTutor = res.cadetTutor;
    if (patch && patch.reset)
      showToast((state.operationsTranslations && state.operationsTranslations.cadetResetToast) || 'Cadet milestones reset.');
    return true;
  }
  return false;
}

export function toggleWebBindsTrainer() {
  const open = getActiveSubTab('controls-deck') !== 'trainer';
  selectSubTab('controls-deck', open ? 'trainer' : 'deck');
  if (open) {
    void refreshWebBindsTrainer(0);
  } else {
    if (_bindsTrainerTimer) { clearTimeout(_bindsTrainerTimer); _bindsTrainerTimer = null; }
    if (_bindsTrainerAbort) {
      try { _bindsTrainerAbort.abort(); } catch { }
      _bindsTrainerAbort = null;
    }
  }
}

export function refreshWebBindsTrainer(debounceMs = 0) {
  if (_bindsTrainerTimer) {
    clearTimeout(_bindsTrainerTimer);
    _bindsTrainerTimer = null;
  }
  const runFetch = async () => {
    const body = document.getElementById('webBindsTrainerBody');
    const countEl = document.getElementById('webBindsTrainerCount');
    if (!body) return;
    const ctx = document.getElementById('webBindsContextFilter')?.value || 'all';
    const dev = document.getElementById('webBindsDeviceFilter')?.value || 'all';
    const q = (document.getElementById('webBindsSearchFilter')?.value || '').trim();
    const seq = ++_bindsTrainerSeq;
    if (_bindsTrainerAbort) {
      try { _bindsTrainerAbort.abort(); } catch { }
    }
    const ac = new AbortController();
    _bindsTrainerAbort = ac;
    try {
      const qs = new URLSearchParams({ context: ctx, device: dev, q });
      const res = await fetchWithTimeout(`/api/controls/trainer?${qs.toString()}`, { signal: ac.signal, cache: 'no-store' }, 5000);
      if (res.status === 401) { location.replace('/login'); return; }
      if (seq !== _bindsTrainerSeq) return;
      if (!res.ok) {
        if (countEl) countEl.textContent = `⚠ HTTP ${res.status}`;
        return;
      }
      const data = await safeReadJson(res);
      if (!data || seq !== _bindsTrainerSeq) return;
      const entries = Array.isArray(data.entries) ? data.entries : [];
      body.textContent = '';
      if (entries.length === 0) {
        const tr = document.createElement('tr');
        const td = document.createElement('td');
        td.colSpan = 4;
        td.style.color = 'var(--hud-muted)';
        td.textContent = (state.deckTranslations && state.deckTranslations.bindsTrainerEmpty) || 'No bindings match the current filters.';
        tr.appendChild(td);
        body.appendChild(tr);
      } else {
        for (const e of entries) {
          const tr = document.createElement('tr');
          const tdAct = document.createElement('td');
          tdAct.textContent = e.displayName || e.actionId || '';
          const tdCtx = document.createElement('td');
          tdCtx.textContent = e.contextKey || '';
          const tdPri = document.createElement('td');
          tdPri.textContent = e.primaryBind || '—';
          const tdSec = document.createElement('td');
          tdSec.textContent = e.secondaryBind || '—';
          tr.append(tdAct, tdCtx, tdPri, tdSec);
          body.appendChild(tr);
        }
      }
      if (countEl) {
        const preset = data.presetName || '';
        countEl.textContent = `${preset} · ${data.returnedCount ?? entries.length}/${data.totalCount ?? entries.length}`;
      }
      setSubTabBadge('controls-deck', 'trainer', countTableBodyRows('webBindsTrainerBody'));
    } catch (err) {
      if (seq === _bindsTrainerSeq && err?.name !== 'AbortError' && countEl)
        countEl.textContent = `⚠ ${err?.message || err}`;
    }
    finally {
      if (_bindsTrainerAbort === ac) _bindsTrainerAbort = null;
    }
  };
  if (debounceMs > 0)
    _bindsTrainerTimer = setTimeout(() => { void runFetch(); }, debounceMs);
  else
    void runFetch();
}

export function exportWebUniversalCsv() {
  const select = document.getElementById('webUniversalCsvDataset');
  const dataset = (select?.value || 'jumps').trim().toLowerCase();
  const allowed = new Set(['jumps', 'exobiology', 'carrier', 'mining', 'cargo']);
  if (!allowed.has(dataset)) return;
  void downloadWebApiFile(`/api/export/${encodeURIComponent(dataset)}.csv`, `hudnopy-${dataset}.csv`);
}
