// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Web/js/detail-popup.js
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Interactive row, header-module, and dashboard-card detail overlay with COVAS follow-up.
// -----------------------------------------------------------------------------

import { state, WEB_DASHBOARD_CARD_IDS } from './state.js';
import { copyWebQuickText, escapeHtml, formatNumber, formatText, isRedactedValue, postWebJson, safeHttpsUrl, safeReadJson, showToast, switchTab, updateSectionTabs } from './utils.js';
import { appendWebAiChatBubble, renderWebCovasProposalPopup, setWebAiControlsBusy } from './covas.js';
import { refreshWebGalaxyStatus, searchWebArdentMarket } from './operations.js';
import { selectSubTab } from './subtabs.js';

let _routeIntelAbort = null;

function isWebCreditsHidden() {
  return !!(state.lastPayload?.streamerPrivacy?.activeForWeb && state.lastPayload?.streamerPrivacy?.hideCredits);
}

function getVisibleDashboardCardIds() {
  const nodes = [...document.querySelectorAll('#tab-dashboard .dashboard-overview > .dashboard-tappable[data-dash-card]')];
  const visible = nodes
    .filter(el => !el.hidden && !el.classList.contains('layout-user-hidden'))
    .map(el => el.getAttribute('data-dash-card') || '')
    .filter(id => WEB_DASHBOARD_CARD_IDS.includes(id));
  return visible.length > 0 ? visible : WEB_DASHBOARD_CARD_IDS;
}

function renderDetailFieldsHtml(fields) {
  return fields.map(f => {
    const val = String(f.value ?? '—');
    const wide = val.length > 48 || val.includes('\n') ? ' wide' : '';
    return `<div class="row-detail-field${wide}">` +
      `<div class="row-detail-field-label">${escapeHtml(f.label)}</div>` +
      `<div class="row-detail-field-value">${escapeHtml(val)}</div>` +
      `</div>`;
  }).join('');
}

function getNavigableWebTableRows(table) {
  if (!table) return [];
  return [...table.querySelectorAll('tbody tr')].filter(r => {
    const c = r.children;
    return c.length > 0 && !(c.length === 1 && c[0].hasAttribute('colspan'));
  });
}

export function openWebRowDetailFromTr(tr) {
  const table = tr.closest('table.hud-table');
  if (!table) return;
  const cells = [...tr.children];
  if (!cells.length) return;
  if (cells.length === 1 && cells[0].hasAttribute('colspan')) return;

  state.rowDetailCovasSeq++;
  state.currentWebRowDetailTr = tr;
  state.currentWebRowDetailTbodyId = tr.parentElement?.id || '';
  const rows = getNavigableWebTableRows(table);
  const rowIndex = Math.max(0, rows.indexOf(tr));
  state.currentWebRowDetailRowIndex = rowIndex;
  const counterEl = document.getElementById('webRowDetailCounter');
  const prevBtn = document.getElementById('btnWebPrevRowDetail');
  const nextBtn = document.getElementById('btnWebNextRowDetail');
  if (counterEl) { counterEl.hidden = false; counterEl.textContent = `${rowIndex + 1} / ${Math.max(1, rows.length)}`; }
  if (prevBtn) { prevBtn.hidden = false; prevBtn.disabled = rowIndex <= 0; }
  if (nextBtn) { nextBtn.hidden = false; nextBtn.disabled = rowIndex + 1 >= rows.length; }

  const headers = [...table.querySelectorAll('thead th')].map(th => (th.textContent || '').trim());
  const fields = [];
  for (let i = 0; i < cells.length; i++) {
    const td = cells[i];
    if (td.classList.contains('bookmark-actions-cell') || td.querySelector('.bookmark-actions-cell')) continue;
    const label = headers[i] || `#${i + 1}`;
    const titleAttr = td.getAttribute('title') || td.querySelector('[title]')?.getAttribute('title') || '';
    let value = (td.textContent || '').trim();
    if (titleAttr && titleAttr !== value && !value.includes(titleAttr)) {
      value = value ? `${value} (${titleAttr})` : titleAttr;
    }
    fields.push({ label, value: value || '—' });
  }
  if (!fields.length) return;

  // Cross-enrich NavRoute row with Spansh plotted waypoint + async local/EDSM/Spansh system intel
  const tbodyId = tr.parentElement?.id || '';
  const opTr = state.operationsTranslations || {};
  let routeSystemNameToEnrich = '';
  let routeSystemNameForCopy = '';
  let routeBaseFieldsSnapshot = null;
  let routeBaseSources = ['NavRoute.json'];
  if (tbodyId === 'routeTableBody' && fields.length > 1) {
    routeSystemNameToEnrich = (fields[1].value || '').replace(/^✓\s*/, '').trim();
    if (isRedactedValue(routeSystemNameToEnrich)) {
      routeSystemNameToEnrich = '';
      routeSystemNameForCopy = '';
    } else {
      routeSystemNameForCopy = routeSystemNameToEnrich;
      const sysNameLower = routeSystemNameToEnrich.toLowerCase();
      const spanshRows = [...document.querySelectorAll('#webSpanshRouteTableBody tr')];
      const matchRow = spanshRows.find(r => r.children.length >= 4 && (r.children[1].textContent || '').trim().toLowerCase() === sysNameLower);
      if (matchRow) {
        const det = (matchRow.children[3].textContent || '').trim();
        if (det) fields.push({ label: opTr.routeSpanshTitle || 'Spansh Route', value: det });
        routeBaseSources.push('Spansh Route');
      }
      routeBaseFieldsSnapshot = fields.map(f => ({ label: f.label, value: f.value }));
      const cacheMap = state.routeSystemIntelCache instanceof Map ? state.routeSystemIntelCache : new Map();
      state.routeSystemIntelCache = cacheMap;
      const cachedIntel = cacheMap.get(sysNameLower);
      if (cachedIntel) {
        cacheMap.delete(sysNameLower);
        cacheMap.set(sysNameLower, cachedIntel);
        (Array.isArray(cachedIntel.fields) ? cachedIntel.fields : []).forEach(f => fields.push(f));
        const allSrc = [...new Set([...routeBaseSources, ...(Array.isArray(cachedIntel.sources) ? cachedIntel.sources : [])])];
        fields.push({ label: opTr.routeIntelSource || 'Source', value: allSrc.join(' + ') });
        routeSystemNameToEnrich = '';
      } else {
        fields.push({ label: opTr.routeIntelSection || 'External Intel', value: opTr.routeIntelLoading || 'Querying EDSM / Spansh...' });
        fields.push({ label: opTr.routeIntelSource || 'Source', value: routeBaseSources.join(' + ') });
      }
    }
  }

  const ardentBtn = document.getElementById('btnWebRowDetailArdent');
  state.webRowDetailArdentCommodity = '';
  if (ardentBtn) {
    const ardentEnabled = !!(state.lastPayload && state.lastPayload.enabledIntegrations && state.lastPayload.enabledIntegrations.ardentMarketApi);
    if ((tbodyId === 'marketTableBody' || tbodyId === 'cargoTableBody') && ardentEnabled && fields[0] && fields[0].value && fields[0].value !== '—') {
      state.webRowDetailArdentCommodity = fields[0].value;
      ardentBtn.hidden = false;
    } else {
      ardentBtn.hidden = true;
    }
  }

  let title = fields[0].value;
  if (tbodyId === 'webGalnetTableBody' && fields.length > 1) {
    title = fields[1].value;
  } else if (fields.length > 1 && (fields[0].label === '#' || /^\d+$/.test(fields[0].value))) {
    title = `${fields[0].label}${fields[0].value} · ${fields[1].value}`;
  }

  const card = table.closest('.hud-card');
  const h3Span = card?.querySelector('h3 span, h4 span') || card?.querySelector('h3, h4');
  const category = (h3Span?.textContent || card?.dataset.sectionTitle || 'DETALLE').trim();

  const overlay = document.getElementById('webRowDetailOverlay');
  const catEl = document.getElementById('webRowDetailCategory');
  const titleEl = document.getElementById('webRowDetailTitle');
  const fieldsEl = document.getElementById('webRowDetailFields');
  if (!overlay || !catEl || !titleEl || !fieldsEl) return;

  catEl.textContent = category;
  titleEl.textContent = title;
  const dp = (state.lastPayload && state.lastPayload.detailPopup) || {};
  const rowContextActions = [];
  const detailTbodyId = tr.parentElement?.id || '';
  const stateObj = (state.lastPayload && state.lastPayload.state) || {};
  const addWebFieldIfNew = (label, value) => {
    if (!label || value === null || value === undefined) return;
    const str = String(value).trim();
    if (!str || str === '—' || str === '---') return;
    if (fields.some(f => f.label.toLowerCase() === label.toLowerCase())) return;
    fields.push({ label, value: str });
  };

  if (detailTbodyId === 'explorationBodiesTableBody' && Array.isArray(stateObj.ExplorationBodies)) {
    const rawName = (fields[0]?.value || '').replace(/^[\s└─]+/, '').trim();
    const body = stateObj.ExplorationBodies.find(b => b.BodyName === rawName || b.HierarchyName === fields[0]?.value);
    if (body) {
      if (typeof body.Landable === 'boolean') addWebFieldIfNew(dp.landable || 'Landable', body.Landable ? (dp.yes || 'Yes') : (dp.no || 'No'));
      if (typeof body.SurfaceGravity === 'number') addWebFieldIfNew(dp.gravity || 'Gravity', `${(body.SurfaceGravity / 9.80665).toFixed(2)} G`);
      if (typeof body.SurfaceTemperatureKelvin === 'number') addWebFieldIfNew(dp.temperature || 'Temperature', `${Math.round(body.SurfaceTemperatureKelvin)} K`);
      addWebFieldIfNew(dp.atmosphere || 'Atmosphere', body.Atmosphere);
      addWebFieldIfNew(dp.volcanism || 'Volcanism', body.Volcanism);
      addWebFieldIfNew(dp.terraforming || 'Terraforming', body.TerraformState);
      if ((body.BiologicalSignalCount || 0) > 0 || (body.GeologicalSignalCount || 0) > 0)
        addWebFieldIfNew(dp.signals || 'Signals', `Bio: ${body.BiologicalSignalCount || 0} · Geo: ${body.GeologicalSignalCount || 0}`);
      if (Array.isArray(body.Genuses) && body.Genuses.length) addWebFieldIfNew(dp.bioGenuses || 'Bio genuses', body.Genuses.join(', '));
      if (Array.isArray(body.AnalysedSpecies) && body.AnalysedSpecies.length) addWebFieldIfNew(dp.analysedSpecies || 'Analysed species', body.AnalysedSpecies.join(', '));
      addWebFieldIfNew(dp.predictedExo || 'Predicted exobiology', body.PredictedExobiology);
      if (body.EstimatedExobiologyCredits > 0) addWebFieldIfNew(dp.exoValue || 'Exobiology value', `${formatNumber(body.EstimatedExobiologyCredits)} CR`);
      if (Array.isArray(body.Rings) && body.Rings.length)
        addWebFieldIfNew(dp.rings || 'Rings', body.Rings.map(r => `${r.Name} (${r.RingClass || ''})`).join('\n'));
      if (Array.isArray(body.Materials) && body.Materials.length)
        addWebFieldIfNew(dp.materials || 'Materials', [...body.Materials].sort((a, b) => (b.Percent || 0) - (a.Percent || 0)).slice(0, 8).map(m => `${m.Name} ${(m.Percent || 0).toFixed(1)}%`).join(', '));
      if (Array.isArray(body.Stations) && body.Stations.length) addWebFieldIfNew(dp.stations || 'Stations', body.Stations.join(', '));
      if (typeof body.WasDiscovered === 'boolean') addWebFieldIfNew(dp.previouslyDiscovered || 'Previously discovered', body.WasDiscovered ? (dp.yes || 'Yes') : (dp.firstDiscovery || 'No'));
      addWebFieldIfNew(dp.dataSource || 'Data source', body.DataSource);
      if (!isRedactedValue(body.BodyName)) rowContextActions.push({ label: `📋 ${body.BodyName}`, onClick: () => copyWebQuickText(body.BodyName) });
    }
  } else if (detailTbodyId === 'shipModulesTableBody' && Array.isArray(stateObj.ShipModules)) {
    const mod = stateObj.ShipModules.find(m => m.DisplayName === fields[0]?.value || m.Slot === fields[0]?.value);
    if (mod) {
      addWebFieldIfNew(dp.slot || 'Slot', mod.Slot);
      addWebFieldIfNew(dp.state || 'State', mod.On ? (dp.active || 'Active') : (dp.off || 'Off'));
      addWebFieldIfNew(dp.priority || 'Priority', mod.Priority);
      if (mod.PowerDrawMw > 0) addWebFieldIfNew(dp.powerDraw || 'Power draw', `${mod.PowerDrawMw.toFixed(2)} MW`);
      addWebFieldIfNew(dp.health || 'Health', `${Math.round(mod.HealthPercent ?? 100)}%`);
      if (mod.AmmoInClip != null || mod.AmmoInHopper != null)
        addWebFieldIfNew(dp.ammo || 'Ammo', `${mod.AmmoInClip ?? 0} / ${mod.AmmoInHopper ?? 0}`);
      addWebFieldIfNew(dp.engineering || 'Engineering', mod.Engineering);
    }
  } else if (detailTbodyId === 'missionsTableBody' && Array.isArray(stateObj.ActiveMissions)) {
    const m = stateObj.ActiveMissions[rowIndex];
    if (m) {
      addWebFieldIfNew(dp.faction || 'Faction', m.Faction);
      addWebFieldIfNew(dp.destStation || 'Destination station', m.DestinationStation);
      if (m.Reward > 0) addWebFieldIfNew(dp.reward || 'Reward', `${formatNumber(m.Reward)} CR`);
      if (!isRedactedValue(m.DestinationSystem)) rowContextActions.push({ label: `📋 ${m.DestinationSystem}`, onClick: () => copyWebQuickText(m.DestinationSystem) });
    }
  } else if (detailTbodyId === 'cargoTableBody' && Array.isArray(stateObj.CargoInventory)) {
    const c = stateObj.CargoInventory.find(x => (x.DisplayName || x.Name) === fields[0]?.value || x.Name === fields[0]?.value);
    if (c) {
      addWebFieldIfNew(dp.state || 'State', c.Stolen > 0 ? (dp.stolen || 'Stolen') : (dp.legal || 'Legal'));
      addWebFieldIfNew(dp.vessel || 'Vessel', c.Vessel);
      if (c.MissionId) addWebFieldIfNew(dp.mission || 'Mission', dp.missionCargo || 'Mission cargo');
    }
  } else if (detailTbodyId === 'materialsTableBody' && Array.isArray(stateObj.MaterialsInventory)) {
    const mat = stateObj.MaterialsInventory.find(x => (x.DisplayName || x.Name) === fields[0]?.value || x.Name === fields[0]?.value);
    if (mat) {
      if (mat.CountWithCapacityDisplay) addWebFieldIfNew(dp.capacity || 'Capacity', mat.CountWithCapacityDisplay);
      if (mat.Grade) addWebFieldIfNew(dp.rarity || 'Rarity', `G${mat.Grade}`);
      if (mat.WishlistTarget > 0) addWebFieldIfNew(dp.wishlist || 'Wishlist', `★ ${mat.Count} / ${mat.WishlistTarget}`);
      const matName = mat.DisplayName || mat.Name;
      if (!isRedactedValue(matName)) rowContextActions.push({ label: `📋 ${matName}`, onClick: () => copyWebQuickText(matName) });
    }
  } else if (detailTbodyId === 'engineersTableBody' && !isRedactedValue(fields[0]?.value)) {
    const engName = fields[0].value;
    rowContextActions.push({ label: `📋 ${engName}`, onClick: () => copyWebQuickText(engName) });
  } else if (detailTbodyId === 'webStoredShipsTableBody' && Array.isArray(stateObj.StoredShips)) {
    const sh = stateObj.StoredShips[rowIndex];
    if (sh && !isRedactedValue(sh.StarSystem)) rowContextActions.push({ label: `📋 ${sh.StarSystem}`, onClick: () => copyWebQuickText(sh.StarSystem) });
  } else if (detailTbodyId === 'webStoredModulesTableBody') {
    const sysName = String(fields[2]?.value ?? '').trim();
    if (!isRedactedValue(sysName)) {
      rowContextActions.push({ label: `📋 ${sysName}`, onClick: () => copyWebQuickText(sysName) });
    }
  } else if (detailTbodyId === 'webCommunityGoalsTableBody' && Array.isArray(stateObj.CommunityGoals)) {
    const cg = stateObj.CommunityGoals[rowIndex];
    if (cg && !isRedactedValue(cg.StarSystem)) rowContextActions.push({ label: `📋 ${cg.StarSystem}`, onClick: () => copyWebQuickText(cg.StarSystem) });
  } else if (detailTbodyId === 'spanshStationsTableBody' && !isRedactedValue(fields[0]?.value)) {
    const stName = fields[0].value;
    rowContextActions.push({ label: `📋 ${stName}`, onClick: () => copyWebQuickText(stName) });
  } else if (detailTbodyId === 'webGalnetTableBody') {
    const articles = (state.lastPayload && Array.isArray(state.lastPayload.galnetArticles)) ? state.lastPayload.galnetArticles : [];
    const art = articles[rowIndex];
    const bodyText = (tr.dataset.body || art?.Body || '').trim();
    if (bodyText) {
      addWebFieldIfNew(dp.content || 'Content', bodyText);
      const speakText = `${title}. ${bodyText}`;
      if (typeof window !== 'undefined' && 'speechSynthesis' in window) {
        rowContextActions.push({
          label: dp.readAloud || '🗣 Read',
          onClick: () => {
            try {
              window.speechSynthesis.cancel();
              const u = new SpeechSynthesisUtterance(speakText);
              u.lang = state.sectionLanguage || 'en-GB';
              window.speechSynthesis.speak(u);
            } catch { }
          }
        });
      }
    }
  } else if (detailTbodyId === 'journalTableBody' || detailTbodyId === 'explorationTableBody' || detailTbodyId === 'surfaceEventsTableBody') {
    const spoken = fields.map(f => f.value).filter(v => v && v !== '—').join('. ');
    if (spoken && 'speechSynthesis' in window) {
      rowContextActions.push({
        label: `🗣 ${dp.readAloud || 'Read aloud'}`,
        onClick: () => {
          try {
            window.speechSynthesis.cancel();
            const u = new SpeechSynthesisUtterance(spoken);
            u.lang = state.sectionLanguage || 'en-GB';
            window.speechSynthesis.speak(u);
          } catch { }
        }
      });
    }
  }

  fieldsEl.innerHTML = renderDetailFieldsHtml(fields);

  state.currentWebRowDetailText = `${category}: ${title}\n` + fields.map(f => `${f.label}: ${f.value}`).join('\n');
  if (routeSystemNameForCopy) {
    const sysCopy = routeSystemNameForCopy;
    rowContextActions.push({ label: `📋 ${sysCopy}`, onClick: () => copyWebQuickText(sysCopy) });
  }
  const covasBox = document.getElementById('webRowDetailCovasBox');
  if (covasBox) covasBox.hidden = true;
  const covasKind = resolveWebCovasKind(detailTbodyId, category);
  state.currentWebRowDetailCovasPrompt = buildWebCovasDetailPrompt(covasKind, category, title, fields);
  const wasOverlayHidden = overlay.hidden;
  if (wasOverlayHidden) {
    state.lastRowDetailTrigger = document.activeElement instanceof HTMLElement ? document.activeElement : null;
  }
  renderWebRowDetailContextActions(rowContextActions);
  overlay.hidden = false;
  if (wasOverlayHidden) {
    const closeFocus = overlay.querySelector('[data-action="close-row-detail"], .row-detail-actions button:not([disabled]):not([hidden]), button:not([disabled]):not([hidden])');
    if (closeFocus && typeof closeFocus.focus === 'function') closeFocus.focus();
  }

  const myIntelSeq = ++state.routeIntelSeq;
  if (routeSystemNameToEnrich && routeBaseFieldsSnapshot) {
    const targetTr = tr;
    const targetKey = routeSystemNameToEnrich.toLowerCase();
    const applyRouteFallback = () => {
      if (myIntelSeq !== state.routeIntelSeq || state.currentWebRowDetailTr !== targetTr || overlay.hidden) return;
      const fallback = [
        ...routeBaseFieldsSnapshot,
        { label: opTr.routeIntelSection || 'External Intel', value: opTr.routeIntelUnavailable || 'Unavailable' },
        { label: opTr.routeIntelSource || 'Source', value: routeBaseSources.join(' + ') }
      ];
      fieldsEl.innerHTML = renderDetailFieldsHtml(fallback);
      state.currentWebRowDetailText = `${category}: ${title}\n` + fallback.map(f => `${f.label}: ${f.value}`).join('\n');
      state.currentWebRowDetailCovasPrompt = buildWebCovasDetailPrompt(covasKind, category, title, fallback);
    };
    if (_routeIntelAbort) {
      try { _routeIntelAbort.abort(); } catch { }
      _routeIntelAbort = null;
    }
    const ac = typeof AbortController !== 'undefined' ? new AbortController() : null;
    _routeIntelAbort = ac;
    const timer = ac ? setTimeout(() => ac.abort(), 15000) : null;
    fetch(`/api/route/system-intel?system=${encodeURIComponent(routeSystemNameToEnrich)}`, ac ? { signal: ac.signal } : undefined)
      .then(async r => {
        if (r.status === 401) { location.replace('/login'); return null; }
        return r.ok ? safeReadJson(r) : null;
      })
      .then(data => {
        if (!data || !data.success) {
          applyRouteFallback();
          return;
        }
        const cacheMap = state.routeSystemIntelCache instanceof Map ? state.routeSystemIntelCache : new Map();
        state.routeSystemIntelCache = cacheMap;
        cacheMap.delete(targetKey);
        cacheMap.set(targetKey, data);
        while (cacheMap.size > 200) {
          const oldest = cacheMap.keys().next().value;
          cacheMap.delete(oldest);
        }
        if (myIntelSeq !== state.routeIntelSeq || state.currentWebRowDetailTr !== targetTr || overlay.hidden) return;
        const merged = [...routeBaseFieldsSnapshot, ...(Array.isArray(data.fields) ? data.fields : [])];
        const allSrc = [...new Set([...routeBaseSources, ...(Array.isArray(data.sources) ? data.sources : [])])];
        merged.push({ label: opTr.routeIntelSource || 'Source', value: allSrc.join(' + ') });
        fieldsEl.innerHTML = renderDetailFieldsHtml(merged);
        state.currentWebRowDetailText = `${category}: ${title}\n` + merged.map(f => `${f.label}: ${f.value}`).join('\n');
        state.currentWebRowDetailCovasPrompt = buildWebCovasDetailPrompt(covasKind, category, title, merged);
      })
      .catch(() => { applyRouteFallback(); })
      .finally(() => {
        if (timer) clearTimeout(timer);
        if (_routeIntelAbort === ac) _routeIntelAbort = null;
      });
  }
}



function resolveWebCovasKind(tbodyId, category) {
  if (tbodyId === 'explorationBodiesTableBody') return 'body';
  if (tbodyId === 'routeTableBody' || tbodyId === 'spanshStationsTableBody') return 'system';
  if (tbodyId === 'missionsTableBody' || tbodyId === 'webCommunityGoalsTableBody') return 'mission';
  if (tbodyId === 'shipModulesTableBody' || tbodyId === 'engineersTableBody' || tbodyId === 'webStoredShipsTableBody' || tbodyId === 'webStoredModulesTableBody') return 'module';
  if (tbodyId === 'cargoTableBody' || tbodyId === 'materialsTableBody' || tbodyId === 'marketTableBody') return 'cargo';
  if (tbodyId === 'webGalnetTableBody') return 'galnet';
  const cat = String(category || '').toLowerCase();
  if (cat.includes('diagnos')) return 'diagnostic';
  return 'generic';
}

function buildWebCovasDetailPrompt(kind, category, title, fields) {
  const dp = (state.lastPayload && state.lastPayload.detailPopup) || {};
  let summary = String(title || '').trim();
  for (const f of (fields || [])) {
    const val = String(f.value ?? '').replace(/[\r\n]+/g, ' ').trim();
    if (!val || val === '—') continue;
    const piece = `; ${f.label}: ${val}`;
    if (summary.length + piece.length > 950) {
      const rem = Math.max(0, 950 - summary.length);
      if (rem > 16) summary += piece.slice(0, rem) + '…';
      break;
    }
    summary += piece;
  }
  if (!summary) summary = `${category}: ${title}`;
  const templates = {
    body: dp.covasPromptBody || 'Analyze this celestial body and advise whether it is worth landing or mapping: {0}',
    system: dp.covasPromptSystem || 'Give me a brief tactical summary of this system or route: {0}',
    mission: dp.covasPromptMission || 'Summarize this mission and what I should prepare before heading to the destination: {0}',
    module: dp.covasPromptModule || 'Give me brief tactical advice on this ship module or engineer: {0}',
    cargo: dp.covasPromptCargo || 'What is this cargo or material mainly used for, and should I keep or sell it? {0}',
    galnet: dp.covasPromptGalnet || 'Summarize this GalNet news article and its galactic impact briefly: {0}',
    diagnostic: dp.covasPromptDiagnostic || 'Explain briefly what this HUDnopy diagnostic issue means and whether it affects flight: {0}',
    generic: dp.covasPromptGeneric || 'Give me a brief, helpful cockpit summary or advice about this item: {0}'
  };
  return formatText(templates[kind] || templates.generic, summary);
}

function canShowWebRowDetailCovas() {
  return !!(state.lastPayload && state.lastPayload.aiCopilotEnabled)
    && !state.webAiHandsFreeActive
    && !(state.lastPayload && state.lastPayload.aiHandsFreeActive)
    && !!state.currentWebRowDetailCovasPrompt;
}

export function refreshWebRowDetailCovasButtonState() {
  if (!state.currentWebRowDetailCovasBtn) return;
  const dp = (state.lastPayload && state.lastPayload.detailPopup) || {};
  if (!canShowWebRowDetailCovas()) {
    state.currentWebRowDetailCovasBtn.hidden = true;
    return;
  }
  state.currentWebRowDetailCovasBtn.hidden = false;
  state.currentWebRowDetailCovasBtn.disabled = state.webAiBusy;
  state.currentWebRowDetailCovasBtn.textContent = state.webAiBusy
    ? `⏳ ${dp.covasThinking || 'COVAS is thinking...'}`
    : `🤖 ${dp.askCovas || 'Ask COVAS'}`;
}


async function askWebCovasFromRowDetail() {
  if (state.webAiBusy || !state.currentWebRowDetailCovasPrompt || !canShowWebRowDetailCovas()) return;
  const prompt = state.currentWebRowDetailCovasPrompt;
  const mySeq = ++state.rowDetailCovasSeq;
  const myChatEpoch = state.webAiChatEpoch;
  const targetTr = state.currentWebRowDetailTr;
  const targetDashIdx = state.currentWebDashboardCardIndex;
  const overlay = document.getElementById('webRowDetailOverlay');
  const dp = (state.lastPayload && state.lastPayload.detailPopup) || {};
  const box = document.getElementById('webRowDetailCovasBox');
  const replyEl = document.getElementById('webRowDetailCovasReply');
  const openBtn = document.getElementById('btnWebOpenRowDetailInCovas');
  if (box) box.hidden = false;
  if (replyEl) replyEl.textContent = `⏳ ${dp.covasThinking || 'COVAS is thinking...'}`;
  if (openBtn) openBtn.textContent = `💬 ${dp.openInCovas || 'Open in COVAS'}`;

  appendWebAiChatBubble('CMDR', prompt);

  setWebAiControlsBusy(true);
  try {
    const data = await postWebJson('/api/ai/ask', { prompt }, { timeoutMs: 90000 });
    const reply = typeof data?.reply === 'string' ? data.reply.trim() : '';
    if (reply && myChatEpoch === state.webAiChatEpoch) appendWebAiChatBubble('COVAS', reply);
    else if (!reply && (data?.success === false || data?.ok === false) && data?.message && myChatEpoch === state.webAiChatEpoch) {
      appendWebAiChatBubble('COVAS', `⚠ ${data.message}`);
    }
    if (Array.isArray(data?.proposals)) {
      renderWebCovasProposalPopup({ pendingAiProposals: data.proposals });
    }
    const sameTarget = mySeq === state.rowDetailCovasSeq && state.currentWebRowDetailTr === targetTr && state.currentWebDashboardCardIndex === targetDashIdx && overlay && !overlay.hidden;
    if (replyEl && sameTarget) replyEl.textContent = reply || (data?.message ? `⚠ ${data.message}` : '---');
  } catch (err) {
    const errText = `⚠ ${String(err)}`;
    if (myChatEpoch === state.webAiChatEpoch) appendWebAiChatBubble('COVAS', errText);
    const sameTarget = mySeq === state.rowDetailCovasSeq && state.currentWebRowDetailTr === targetTr && state.currentWebDashboardCardIndex === targetDashIdx && overlay && !overlay.hidden;
    if (replyEl && sameTarget) replyEl.textContent = errText;
  } finally {
    setWebAiControlsBusy(false);
  }
}

export function openWebRowDetailInCovas() {
  closeWebRowDetail();
  const actBtn = document.querySelector('nav.tabs button[data-action="switch-tab"][data-arg="activity"]');
  if (actBtn) switchTab('activity', actBtn);
  const aiSec = document.querySelector('#tab-activity .module-section[data-section-key="ai-copilot"]');
  if (aiSec) {
    document.querySelectorAll('#tab-activity .module-section').forEach(el => el.classList.toggle('active', el === aiSec));
    state.activeSectionByTab.set('tab-activity', aiSec.dataset.sectionTitle || null);
    updateSectionTabs();
  }
  selectSubTab('act-ai', 'chat');
  const input = document.getElementById('webAiPrompt');
  if (input && typeof input.focus === 'function') input.focus();
}

function renderWebRowDetailContextActions(actions) {
  const wrap = document.getElementById('webRowDetailContextActions');
  if (!wrap) return;
  wrap.replaceChildren();
  state.currentWebRowDetailCovasBtn = null;
  for (const act of (actions || [])) {
    const btn = document.createElement('button');
    btn.type = 'button';
    btn.className = 'deck-button';
    btn.textContent = act.label;
    btn.onclick = act.onClick;
    wrap.append(btn);
  }
  if (canShowWebRowDetailCovas()) {
    const covasBtn = document.createElement('button');
    covasBtn.type = 'button';
    covasBtn.className = 'deck-button';
    covasBtn.onclick = () => askWebCovasFromRowDetail();
    state.currentWebRowDetailCovasBtn = covasBtn;
    wrap.append(covasBtn);
    refreshWebRowDetailCovasButtonState();
  }
  wrap.hidden = wrap.children.length === 0;
}


export function openWebStandaloneDetail(category, title, fields, actions) {
  state.rowDetailCovasSeq++;
  state.routeIntelSeq++;
  if (_routeIntelAbort) {
    try { _routeIntelAbort.abort(); } catch { }
    _routeIntelAbort = null;
  }
  state.currentWebRowDetailTr = null;
  state.currentWebRowDetailTbodyId = '';
  state.currentWebRowDetailRowIndex = -1;
  state.currentWebDashboardCardIndex = -1;
  const prevBtn = document.getElementById('btnWebPrevRowDetail');
  const nextBtn = document.getElementById('btnWebNextRowDetail');
  const counterEl = document.getElementById('webRowDetailCounter');
  const ardentBtn = document.getElementById('btnWebRowDetailArdent');
  if (prevBtn) prevBtn.hidden = true;
  if (nextBtn) nextBtn.hidden = true;
  if (counterEl) counterEl.hidden = true;
  if (ardentBtn) ardentBtn.hidden = true;

  const overlay = document.getElementById('webRowDetailOverlay');
  const catEl = document.getElementById('webRowDetailCategory');
  const titleEl = document.getElementById('webRowDetailTitle');
  const fieldsEl = document.getElementById('webRowDetailFields');
  if (!overlay || !catEl || !titleEl || !fieldsEl) return;

  catEl.textContent = category;
  titleEl.textContent = title;
  fieldsEl.innerHTML = renderDetailFieldsHtml(fields);
  state.currentWebRowDetailText = `${category}: ${title}\n` + fields.map(f => `${f.label}: ${f.value}`).join('\n');
  const covasBox = document.getElementById('webRowDetailCovasBox');
  if (covasBox) covasBox.hidden = true;
  state.currentWebRowDetailCovasPrompt = buildWebCovasDetailPrompt(resolveWebCovasKind('', category), category, title, fields);
  const wasOverlayHidden = overlay.hidden;
  if (wasOverlayHidden) {
    state.lastRowDetailTrigger = document.activeElement instanceof HTMLElement ? document.activeElement : null;
  }
  renderWebRowDetailContextActions(actions || []);
  overlay.hidden = false;
  if (wasOverlayHidden) {
    const closeFocus = overlay.querySelector('[data-action="close-row-detail"], .row-detail-actions button:not([disabled]):not([hidden]), button:not([disabled]):not([hidden])');
    if (closeFocus && typeof closeFocus.focus === 'function') closeFocus.focus();
  }
}

export function openWebHeaderModuleDetail(module) {
  const dp = (state.lastPayload && state.lastPayload.detailPopup) || {};
  const s = (state.lastPayload && state.lastPayload.state) || {};
  const fields = [];
  const actions = [];
  let title = module.Value || module.Label;

  switch (module.Id) {
    case 'system':
    case 'location':
      title = (s.CurrentSystem && s.CurrentSystem !== '---') ? s.CurrentSystem : title;
      fields.push({ label: dp.system || 'System', value: s.CurrentSystem || '---' });
      if (s.BodyName) fields.push({ label: dp.body || 'Body', value: s.BodyName });
      if (s.StationName) fields.push({ label: dp.station || 'Station', value: s.StationName });
      if (s.Allegiance) fields.push({ label: dp.allegiance || 'Allegiance', value: s.Allegiance });
      if (s.Economy) fields.push({ label: dp.economy || 'Economy', value: s.Economy });
      if (s.SecurityLevel) fields.push({ label: dp.security || 'Security', value: s.SecurityLevel });
      if (s.CurrentSystemNote) fields.push({ label: dp.note || 'Note', value: s.CurrentSystemNote });
      if (s.CurrentSystem && !isRedactedValue(s.CurrentSystem)) {
        const sys = s.CurrentSystem;
        actions.push({ label: `📋 ${sys}`, onClick: () => copyWebQuickText(sys) });
      }
      break;
    case 'route':
    case 'jumps': {
      const route = Array.isArray(s.NavRoute) ? s.NavRoute : [];
      const dest = route.length > 0 ? route[route.length - 1].StarSystem : (s.JumpTargetSystem || '');
      title = dest || title;
      fields.push({ label: dp.destination || 'Destination', value: dest || '—' });
      fields.push({ label: dp.jumpsRemaining || 'Jumps remaining', value: route.length > 0 ? String(Math.max(0, route.length - 1)) : '0' });
      if (s.JumpTargetSystem) fields.push({ label: dp.nextJump || 'Next jump', value: `${s.JumpTargetSystem} (${s.JumpTargetStarClass || '?'})` });
      if (typeof s.JumpsToNextFuelStar === 'number') fields.push({ label: dp.nextFuelStar || 'Next scoopable star', value: String(s.JumpsToNextFuelStar) });
      if (s.RouteHasNoFuelStar) fields.push({ label: dp.fuelWarning || 'Fuel warning', value: dp.noFuelStarWarning || 'No scoopable star on route' });
      if (!isRedactedValue(dest)) actions.push({ label: `📋 ${dest}`, onClick: () => copyWebQuickText(dest) });
      break;
    }
    case 'hullShield': {
      const mods = Array.isArray(s.ShipModules) ? s.ShipModules : [];
      const damaged = mods.filter(m => typeof m.HealthPercent === 'number' && m.HealthPercent < 99.5)
        .sort((a, b) => a.HealthPercent - b.HealthPercent).slice(0, 6)
        .map(m => `${m.DisplayName}: ${Math.round(m.HealthPercent)}%`);
      title = `${s.ShipName || ''} (${s.ShipType || ''})`.trim() || title;
      const hullVal = Number(s.HullHealth) || 0;
      fields.push({ label: dp.hull || 'Hull', value: `${hullVal.toFixed(1).replace(/\.0$/, '')}%` });
      fields.push({ label: dp.shields || 'Shields', value: s.ShieldsUp ? (dp.shieldsUp || 'Up') : (dp.shieldsDown || 'Down') });
      fields.push({ label: dp.hardpoints || 'Hardpoints', value: s.HardpointsDeployed ? (dp.yes || 'Yes') : (dp.no || 'No') });
      fields.push({ label: dp.silentRunning || 'Silent running', value: s.SilentRunning ? (dp.yes || 'Yes') : (dp.no || 'No') });
      fields.push({ label: dp.overheating || 'Overheating', value: s.OverHeating ? (dp.yes || 'Yes') : (dp.no || 'No') });
      fields.push({ label: dp.damagedModules || 'Damaged modules', value: damaged.length ? damaged.join('\n') : (dp.allModulesOk || 'All at 100%') });
      break;
    }
    case 'fuel': {
      const main = Number(s.FuelMain || 0);
      const max = Number(s.FuelMax || 0);
      const pct = max > 0 ? Math.round((main / max) * 100) : 0;
      title = `${main.toFixed(1)} / ${max.toFixed(1)} t (${pct}%)`;
      fields.push({ label: dp.mainTank || 'Main tank', value: `${main.toFixed(2)} / ${max.toFixed(2)} t (${pct}%)` });
      fields.push({ label: dp.reservoir || 'Reservoir', value: `${Number(s.FuelReservoir || 0).toFixed(2)} t` });
      if (s.JumpTargetStarClass) fields.push({ label: dp.targetStar || 'Target star', value: `${s.JumpTargetStarClass} (${s.JumpTargetIsScoopable ? (dp.scoopable || 'Scoopable') : (dp.notScoopable || 'Non-scoopable')})` });
      if (typeof s.JumpsToNextFuelStar === 'number') fields.push({ label: dp.nextFuelStar || 'Next scoopable star', value: String(s.JumpsToNextFuelStar) });
      break;
    }
    case 'cargo': {
      const items = Array.isArray(s.CargoInventory) ? s.CargoInventory : [];
      const top = [...items].sort((a, b) => (b.Count || 0) - (a.Count || 0)).slice(0, 8)
        .map(c => `${c.DisplayName || c.Name}: ${c.Count} t`);
      title = `${s.CargoUsed || 0} / ${s.CargoCapacity || 0} t`;
      fields.push({ label: dp.occupancy || 'Occupancy', value: title });
      fields.push({ label: dp.content || 'Content', value: top.length ? top.join('\n') : (dp.cargoEmpty || 'Cargo hold empty') });
      break;
    }
    case 'target': {
      const t = s.CurrentTarget;
      if (t && (t.PilotName || t.Ship)) {
        title = t.PilotName || t.Ship;
        if (t.Ship) fields.push({ label: dp.ship || 'Ship', value: t.Ship });
        if (t.Faction) fields.push({ label: dp.faction || 'Faction', value: t.Faction });
        if (t.LegalStatus) fields.push({ label: dp.legalStatus || 'Legal status', value: t.LegalStatus });
        if (t.Bounty > 0) fields.push({ label: dp.bounty || 'Bounty', value: `${formatNumber(t.Bounty)} CR` });
        if (typeof t.HullHealth === 'number') fields.push({ label: dp.targetHull || 'Target hull', value: `${Math.round(t.HullHealth)}%` });
        if (typeof t.ShieldHealth === 'number') fields.push({ label: dp.targetShield || 'Target shield', value: `${Math.round(t.ShieldHealth)}%` });
        if (t.Subsystem) fields.push({ label: dp.subsystem || 'Subsystem', value: t.Subsystem });
      } else {
        fields.push({ label: module.Label, value: module.Value || '—' });
      }
      break;
    }
    case 'missions': {
      const ms = Array.isArray(s.ActiveMissions) ? s.ActiveMissions : [];
      title = `${ms.length}`;
      fields.push({ label: dp.activeCount || 'Active', value: String(ms.length) });
      const totalRew = ms.reduce((acc, m) => acc + (Number(m.Reward) || 0), 0);
      if (totalRew > 0) fields.push({ label: dp.totalReward || 'Total reward', value: `${formatNumber(totalRew)} CR` });
      const lines = ms.slice(0, 6).map(m => `${m.Name} → ${m.DestinationSystem || '—'}`);
      if (lines.length) fields.push({ label: dp.summary || 'Summary', value: lines.join('\n') });
      break;
    }
    case 'unsold': {
      const hideCr = isWebCreditsHidden();
      const totalUnsold = (Number(s.UnsoldCartographyCredits) || 0) + (Number(s.UnsoldExobiologyCredits) || 0);
      title = hideCr ? '[HIDDEN]' : `${formatNumber(totalUnsold)} CR`;
      fields.push({ label: dp.unsoldCarto || 'Unsold cartography', value: hideCr ? '[HIDDEN]' : `${formatNumber(s.UnsoldCartographyCredits || 0)} CR` });
      fields.push({ label: dp.unsoldExo || 'Unsold exobiology', value: hideCr ? '[HIDDEN]' : `${formatNumber(s.UnsoldExobiologyCredits || 0)} CR` });
      fields.push({ label: dp.bodiesInSystem || 'Bodies in system', value: String(Array.isArray(s.ExplorationBodies) ? s.ExplorationBodies.length : 0) });
      break;
    }
    case 'pips':
      title = `SYS ${s.PipsSys ?? 0} · ENG ${s.PipsEng ?? 0} · WEP ${s.PipsWep ?? 0}`;
      fields.push({ label: 'SYS', value: String(s.PipsSys ?? 0) });
      fields.push({ label: 'ENG', value: String(s.PipsEng ?? 0) });
      fields.push({ label: 'WEP', value: String(s.PipsWep ?? 0) });
      break;
    default:
      fields.push({ label: module.Label, value: module.Value || '—' });
      if (module.Id === 'credits' && s.ShipName) {
        fields.push({ label: dp.currentShip || 'Current ship', value: `${s.ShipName} (${s.ShipType || ''})` });
      }
      break;
  }

  openWebStandaloneDetail((module.Label || 'DETALLE').toUpperCase(), title, fields, actions);
}

function openWebDashboardCardDetail(index) {
  const payload = state.lastPayload;
  if (!payload || !payload.state) return;
  const visibleIds = getVisibleDashboardCardIds();
  const clamped = Math.max(0, Math.min(visibleIds.length - 1, index));
  const cardId = visibleIds[clamped];
  const s = payload.state;
  const dp = payload.detailPopup || {};
  const dash = payload.dashboardTranslations || payload.dashboard || {};
  const fl = payload.flightTranslations || payload.flight || {};

  let category = '';
  let title = '---';
  const fields = [];
  const actions = [];

  switch (cardId) {
    case 'commander': {
      category = (dash.commanderAndShip || 'COMMANDER & SHIP').toUpperCase();
      title = s.CommanderName || 'CMDR';
      fields.push({ label: dp.currentShip || 'Current ship', value: `${s.ShipName || '---'} (${s.ShipType || '---'} · ${s.ShipIdent || '---'})` });
      fields.push({ label: 'CR', value: isWebCreditsHidden() ? '[HIDDEN]' : `${formatNumber(s.Credits || 0)} CR` });
      fields.push({ label: dp.legalStatus || 'Legal status', value: s.LegalState || '—' });
      if (s.PowerplaySummary) fields.push({ label: 'Powerplay', value: s.PowerplaySummary });
      if (s.InaraProfile && s.InaraProfile.SquadronName) {
        fields.push({ label: 'Squadron', value: s.InaraProfile.SquadronRank ? `${s.InaraProfile.SquadronName} (${s.InaraProfile.SquadronRank})` : s.InaraProfile.SquadronName });
      }
      if (s.Carrier && s.Carrier.Name) {
        fields.push({ label: 'Fleet Carrier', value: `${s.Carrier.Name} (${s.Carrier.Callsign || ''}) · ${s.Carrier.System || ''}` });
      }
      const profileRows = Array.isArray(payload.operationsView?.profile) ? payload.operationsView.profile : [];
      if (profileRows.length > 0) {
        fields.push({ label: dp.summary || 'Summary', value: profileRows.slice(0, 8).map(r => `${r.name || r.Name || ''}: ${r.value || r.Value || ''}`).join('\n') });
      }
      const edsyUrl = safeHttpsUrl(payload.loadoutLinks?.edsyUrl || payload.loadoutLinks?.edsy || '');
      const coriolisUrl = safeHttpsUrl(payload.loadoutLinks?.coriolisUrl || payload.loadoutLinks?.coriolis || '');
      if (edsyUrl) {
        actions.push({ label: fl.exportEdsy || '🔗 EDSY', onClick: () => window.open(edsyUrl, '_blank', 'noopener,noreferrer') });
      }
      if (coriolisUrl) {
        actions.push({ label: fl.exportCoriolis || '🔗 Coriolis', onClick: () => window.open(coriolisUrl, '_blank', 'noopener,noreferrer') });
      }
      break;
    }
    case 'location': {
      category = (dash.currentLocation || 'CURRENT LOCATION').toUpperCase();
      title = (s.CurrentSystem && s.CurrentSystem !== '---') ? s.CurrentSystem : '—';
      fields.push({ label: dp.system || 'System', value: title });
      if (s.StationName) fields.push({ label: dp.station || 'Station', value: s.StationName });
      if (s.BodyName) fields.push({ label: dp.body || 'Body', value: s.BodyName });
      fields.push({ label: dp.security || 'Security', value: s.SecurityLevel || '—' });
      fields.push({ label: dp.economy || 'Economy', value: s.Economy || '—' });
      fields.push({ label: dp.allegiance || 'Allegiance', value: s.Allegiance || '—' });
      if (s.HasLatLong) {
        fields.push({ label: fl.surface || 'Surface', value: `${Number(s.Latitude || 0).toFixed(4)}°, ${Number(s.Longitude || 0).toFixed(4)}° · ${formatNumber(Math.round(s.Altitude || 0))} m · ${Math.round(s.Heading || 0)}°` });
      }
      if (Array.isArray(s.SystemFactions) && s.SystemFactions.length > 0) {
        const facs = [...s.SystemFactions].sort((a, b) => (b.InfluencePercent || 0) - (a.InfluencePercent || 0)).slice(0, 5)
          .map(f => `${f.Name}: ${(Number(f.InfluencePercent) || 0).toFixed(1)}% (${f.FactionState || '—'})`);
        fields.push({ label: dp.faction || 'Faction', value: facs.join('\n') });
      }
      if (s.CurrentSystemNote) fields.push({ label: dp.note || 'Note', value: s.CurrentSystemNote });
      if (title && !isRedactedValue(title)) {
        actions.push({ label: `📋 ${title}`, onClick: () => copyWebQuickText(title) });
        actions.push({ label: '🌐 Inara', onClick: () => window.open(`https://inara.cz/elite/starsystem/?search=${encodeURIComponent(title)}`, '_blank', 'noopener,noreferrer') });
      }
      break;
    }
    case 'vitals': {
      category = (fl.resources || 'SHIP VITALS').toUpperCase();
      title = `${s.ShipName || '---'} (${s.ShipType || '---'})`;
      const fuelPct = s.FuelMax > 0 ? ((s.FuelMain / s.FuelMax) * 100) : 0;
      const hullVal = Number(s.HullHealth) || 0;
      fields.push({ label: dp.hull || 'Hull', value: `${hullVal.toFixed(1).replace(/\.0$/, '')}%` });
      fields.push({ label: dp.shields || 'Shields', value: s.ShieldsUp ? (dp.shieldsUp || 'Active') : (dp.shieldsDown || 'Down') });
      fields.push({ label: dp.mainTank || 'Main tank', value: `${Number(s.FuelMain || 0).toFixed(2)} / ${Number(s.FuelMax || 0).toFixed(2)} t (${fuelPct.toFixed(1)}%)` });
      fields.push({ label: dp.reservoir || 'Reservoir', value: `${Number(s.FuelReservoir || 0).toFixed(2)} t` });
      fields.push({ label: dp.occupancy || 'Cargo', value: `${s.CargoUsed || 0} / ${s.CargoCapacity || 0} t` });
      fields.push({ label: 'PIPS', value: `SYS ${s.PipsSys ?? 0} · ENG ${s.PipsEng ?? 0} · WEP ${s.PipsWep ?? 0}` });
      fields.push({ label: dp.hardpoints || 'Hardpoints', value: s.HardpointsDeployed ? (dp.yes || 'Yes') : (dp.no || 'No') });
      fields.push({ label: dp.overheating || 'Overheating', value: s.OverHeating ? (dp.yes || 'Yes') : (dp.no || 'No') });
      const damaged = (Array.isArray(s.ShipModules) ? s.ShipModules : [])
        .filter(m => {
          const hp = Number(m.HealthPercent);
          return Number.isFinite(hp) && hp < 99.5;
        })
        .sort((a, b) => (Number(a.HealthPercent) || 0) - (Number(b.HealthPercent) || 0))
        .slice(0, 6)
        .map(m => `${m.DisplayName}: ${Math.round(Number(m.HealthPercent) || 0)}%`);
      fields.push({ label: dp.damagedModules || 'Damaged modules', value: damaged.length ? damaged.join('\n') : (dp.allModulesOk || 'All at 100%') });
      break;
    }
    case 'session': {
      const hideCr = isWebCreditsHidden();
      category = (dash.sessionStatsTitle || 'SESSION SUMMARY').toUpperCase();
      const net = Number(s.SessionStats?.NetCredits) || 0;
      title = hideCr ? '[HIDDEN]' : `${net >= 0 ? '+' : ''}${formatNumber(net)} CR`;
      const sumEl = document.getElementById('webSessionStatsSummary');
      const galEl = document.getElementById('webGalaxyStatusLine');
      fields.push({ label: dp.summary || 'Summary', value: sumEl?.textContent || '—' });
      fields.push({ label: dp.unsoldCarto || 'Unsold cartography', value: hideCr ? '[HIDDEN]' : `${formatNumber(s.UnsoldCartographyCredits || 0)} CR` });
      fields.push({ label: dp.unsoldExo || 'Unsold exobiology', value: hideCr ? '[HIDDEN]' : `${formatNumber(s.UnsoldExobiologyCredits || 0)} CR` });
      if (galEl && galEl.textContent) fields.push({ label: 'BGS / Galaxy', value: galEl.textContent });
      actions.push({ label: dp.syncNow || 'Sync now', onClick: () => refreshWebGalaxyStatus() });
      break;
    }
    case 'alerts': {
      category = (dash.visualAlerts || 'VISUAL ALERTS').toUpperCase();
      const alerts = Array.isArray(payload.alerts) ? payload.alerts : [];
      title = alerts.length > 0 ? String(alerts.length) : 'OK';
      if (alerts.length > 0) {
        alerts.slice(0, 8).forEach(al => fields.push({ label: al.Title || al.title || 'Alert', value: al.Message || al.message || '' }));
      } else {
        const alEl = document.getElementById('alertList');
        fields.push({ label: dp.state || 'State', value: alEl?.textContent || '—' });
      }
      break;
    }
    case 'route': {
      category = (dash.nextRoute || 'NEXT ROUTE STAGE').toUpperCase();
      const route = Array.isArray(s.NavRoute) ? s.NavRoute : [];
      const dest = route.length > 0 ? (route[route.length - 1].StarSystem || '') : (s.JumpTargetSystem || '');
      title = dest || '—';
      fields.push({ label: dp.destination || 'Destination', value: title });
      fields.push({ label: dp.jumpsRemaining || 'Jumps remaining', value: String(route.length > 0 ? Math.max(0, route.length - 1) : 0) });
      if (s.JumpTargetSystem) {
        const scoop = s.JumpTargetIsScoopable ? (dp.scoopable || 'Scoopable') : (dp.notScoopable || 'Non-scoopable');
        fields.push({ label: dp.nextJump || 'Next jump', value: `${s.JumpTargetSystem} (${s.JumpTargetStarClass || '?'} · ${scoop})` });
      }
      if (typeof s.JumpsToNextFuelStar === 'number') fields.push({ label: dp.nextFuelStar || 'Next fuel star', value: String(s.JumpsToNextFuelStar) });
      if (s.RouteHasNoFuelStar) fields.push({ label: dp.fuelWarning || 'Fuel warning', value: dp.noFuelStarWarning || 'No fuel star on route' });
      const routeEl = document.getElementById('dashRoute');
      if (routeEl && routeEl.textContent) fields.push({ label: dp.details || 'Details', value: routeEl.textContent });
      const copyTarget = s.JumpTargetSystem || title;
      if (copyTarget && !isRedactedValue(copyTarget)) actions.push({ label: `📋 ${copyTarget}`, onClick: () => copyWebQuickText(copyTarget) });
      break;
    }
    default: {
      category = (dash.recentActivity || 'RECENT ACTIVITY').toUpperCase();
      title = dash.recentActivity || 'Recent Activity';
      const actEl = document.getElementById('dashActivity');
      fields.push({ label: dp.summary || 'Summary', value: actEl?.textContent || '—' });
      break;
    }
  }

  openWebStandaloneDetail(category, title, fields, actions);
  state.currentWebDashboardCardIndex = clamped;
  const prevBtn = document.getElementById('btnWebPrevRowDetail');
  const nextBtn = document.getElementById('btnWebNextRowDetail');
  const counterEl = document.getElementById('webRowDetailCounter');
  if (prevBtn) { prevBtn.hidden = false; prevBtn.disabled = clamped <= 0; }
  if (nextBtn) { nextBtn.hidden = false; nextBtn.disabled = clamped >= visibleIds.length - 1; }
  if (counterEl) { counterEl.hidden = false; counterEl.textContent = `${clamped + 1} / ${visibleIds.length}`; }
}



export function stepWebRowDetail(delta) {
  if (state.currentWebDashboardCardIndex >= 0) {
    const visibleIds = getVisibleDashboardCardIds();
    const nextIdx = Math.min(visibleIds.length - 1, Math.max(0, state.currentWebDashboardCardIndex + delta));
    if (nextIdx !== state.currentWebDashboardCardIndex) openWebDashboardCardDetail(nextIdx);
    return;
  }
  let table = state.currentWebRowDetailTr?.closest('table.hud-table') || null;
  if (!table && state.currentWebRowDetailTbodyId) {
    table = document.getElementById(state.currentWebRowDetailTbodyId)?.closest('table.hud-table') || null;
  }
  if (!table) return;
  const rows = getNavigableWebTableRows(table);
  if (!rows.length) return;
  let idx = state.currentWebRowDetailTr ? rows.indexOf(state.currentWebRowDetailTr) : -1;
  if (idx < 0 && state.currentWebRowDetailRowIndex >= 0) {
    idx = Math.min(rows.length - 1, state.currentWebRowDetailRowIndex);
  }
  const nextIdx = Math.min(rows.length - 1, Math.max(0, (idx < 0 ? 0 : idx) + delta));
  if (nextIdx === idx) return;
  const nextTr = rows[nextIdx];
  if (nextTr.parentElement?.id !== 'explorationBodiesTableBody') {
    nextTr.scrollIntoView({ block: 'nearest' });
  }
  openWebRowDetailFromTr(nextTr);
}

export function closeWebRowDetail() {
  state.currentWebRowDetailTr = null;
  state.currentWebDashboardCardIndex = -1;
  state.currentWebRowDetailTbodyId = '';
  state.currentWebRowDetailRowIndex = -1;
  state.rowDetailCovasSeq++;
  state.routeIntelSeq++;
  if (_routeIntelAbort) {
    try { _routeIntelAbort.abort(); } catch { }
    _routeIntelAbort = null;
  }
  try {
    if (typeof window !== 'undefined' && 'speechSynthesis' in window) window.speechSynthesis.cancel();
  } catch { }
  const overlay = document.getElementById('webRowDetailOverlay');
  if (overlay) overlay.hidden = true;
  const prevTrigger = state.lastRowDetailTrigger;
  state.lastRowDetailTrigger = null;
  if (prevTrigger && prevTrigger.isConnected && typeof prevTrigger.focus === 'function') {
    prevTrigger.focus();
  }
}

export function searchArdentFromRowDetail() {
  const commodity = (state.webRowDetailArdentCommodity || '').trim();
  if (!commodity) return;
  closeWebRowDetail();
  const invBtn = document.querySelector('nav.tabs button[data-action="switch-tab"][data-arg="inventory"]');
  if (invBtn) switchTab('inventory', invBtn);
  const marketSec = document.querySelector('#tab-inventory .module-section[data-section-key="market"]');
  if (marketSec) {
    document.querySelectorAll('#tab-inventory .module-section').forEach(el => el.classList.toggle('active', el === marketSec));
    state.activeSectionByTab.set('tab-inventory', marketSec.dataset.sectionTitle || null);
    updateSectionTabs();
  }
  const input = document.getElementById('webArdentCommodity');
  if (input) input.value = commodity;
  const ardentBtn = document.getElementById('tabBtnInvMarketArdent');
  if (ardentBtn && !ardentBtn.hidden) selectSubTab('inv-market', 'ardent');
  searchWebArdentMarket();
}

export function onWebRowDetailBackdropClick(e) {
  if (e && e.target && e.target.id === 'webRowDetailOverlay') {
    closeWebRowDetail();
  }
}

export function copyWebRowDetail() {
  if (!state.currentWebRowDetailText) return;
  copyWebQuickText(state.currentWebRowDetailText, (state.inputTranslations && state.inputTranslations.webCopied) || '✓ Copied');
}

export function initDetailPopupListeners() {

window.addEventListener('pagehide', () => {
  if (_routeIntelAbort) {
    try { _routeIntelAbort.abort(); } catch { }
    _routeIntelAbort = null;
  }
  try {
    if (typeof window !== 'undefined' && 'speechSynthesis' in window) window.speechSynthesis.cancel();
  } catch { }
});

document.addEventListener('click', e => {
  if (!(e.target instanceof Element)) return;
  if (e.target.closest('button, a, input, select, textarea')) return;
  const tr = e.target.closest('table.hud-table tbody tr');
  if (tr) {
    state.currentWebDashboardCardIndex = -1;
    openWebRowDetailFromTr(tr);
    return;
  }
  if (e.target.closest('[data-stop-propagation="true"]')) return;
  if (document.body.classList.contains('layout-edit-mode')) return;
  const dashCard = e.target.closest('.dashboard-tappable[data-dash-card]');
  if (dashCard) {
    const visibleIds = getVisibleDashboardCardIds();
    const idx = visibleIds.indexOf(dashCard.getAttribute('data-dash-card') || '');
    if (idx >= 0) openWebDashboardCardDetail(idx);
  }
});

document.addEventListener('keydown', e => {
  const overlay = document.getElementById('webRowDetailOverlay');
  if (!overlay || overlay.hidden) return;
  if (e.key === 'Escape') {
    closeWebRowDetail();
  } else if (e.key === 'Tab') {
    const focusables = [...overlay.querySelectorAll('button:not([disabled]):not([hidden]), [href], input:not([disabled]), select:not([disabled]), [tabindex]:not([tabindex="-1"])')]
      .filter(el => el.offsetParent !== null);
    if (!focusables.length) return;
    const first = focusables[0];
    const last = focusables[focusables.length - 1];
    if (e.shiftKey && (document.activeElement === first || !overlay.contains(document.activeElement))) {
      e.preventDefault();
      last.focus();
    } else if (!e.shiftKey && (document.activeElement === last || !overlay.contains(document.activeElement))) {
      e.preventDefault();
      first.focus();
    }
  } else if (e.key === 'ArrowLeft') {
    e.preventDefault();
    stepWebRowDetail(-1);
  } else if (e.key === 'ArrowRight') {
    e.preventDefault();
    stepWebRowDetail(1);
  } else if (e.key === 'ArrowUp' || e.key === 'ArrowDown') {
    const fieldsEl = document.getElementById('webRowDetailFields');
    const covasReply = document.getElementById('webRowDetailCovasReply');
    const isScrollable = (fieldsEl && fieldsEl.scrollHeight > fieldsEl.clientHeight + 2)
      || (covasReply && covasReply.scrollHeight > covasReply.clientHeight + 2);
    if (!isScrollable) {
      e.preventDefault();
      stepWebRowDetail(e.key === 'ArrowUp' ? -1 : 1);
    }
  }
});

(() => {
  const card = document.querySelector('#webRowDetailOverlay .row-detail-card');
  if (!card) return;
  let swipeStartX = null;
  let swipeStartY = null;
  card.addEventListener('touchstart', e => {
    if ((!state.currentWebRowDetailTr && state.currentWebDashboardCardIndex < 0) || !e.changedTouches || e.changedTouches.length !== 1) return;
    swipeStartX = e.changedTouches[0].clientX;
    swipeStartY = e.changedTouches[0].clientY;
  }, { passive: true });
  card.addEventListener('touchend', e => {
    if (swipeStartX === null || swipeStartY === null || (!state.currentWebRowDetailTr && state.currentWebDashboardCardIndex < 0) || !e.changedTouches || e.changedTouches.length !== 1) {
      swipeStartX = null;
      swipeStartY = null;
      return;
    }
    const dx = e.changedTouches[0].clientX - swipeStartX;
    const dy = e.changedTouches[0].clientY - swipeStartY;
    swipeStartX = null;
    swipeStartY = null;
    if (Math.abs(dx) >= 55 && Math.abs(dx) > Math.abs(dy) * 1.4) {
      stepWebRowDetail(dx < 0 ? 1 : -1);
    }
  }, { passive: true });
})();

}
