// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Web/js/render-panels.js
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Spansh, Carrier, Macros, Logbook, Market, Profile, Materials, and Deck tabs renderers.
// -----------------------------------------------------------------------------

import { state } from './state.js';
import { escapeHtml, filterCategoryKey, formatCount, formatText, isValidCssHexColor, marketCategoryKey, renderTableRows, safeHttpsUrl, updateFilterCategories, updateSectionTabs } from './utils.js';
import { sendCmd } from './ws.js';
import { renderMemoized } from './render-helpers.js';
import { countTableBodyRows, setSubTabBadge } from './subtabs.js';

export function renderCarrierTritium(s) {
  const routeLyEl = document.getElementById('webCarrierRouteLy');
  const tritEl = document.getElementById('webCarrierTritiumResult');
  if (!tritEl || !state.flightTranslations) return;
  const rawRouteLy = routeLyEl?.value || '';
  const tritSig = `${state.sectionLanguage || ''}|${rawRouteLy}|${s?.Carrier?.Capacity || 0}|${s?.Carrier?.FreeSpace || 0}|${s?.Carrier?.Cargo || 0}|${s?.Carrier?.Fuel || 0}`;
  if (state.renderSigs.get('webCarrierTritium') === tritSig) return;
  state.renderSigs.set('webCarrierTritium', tritSig);
  const routeLy = parseFloat(rawRouteLy);
  if (Number.isFinite(routeLy) && routeLy > 0) {
    const clampedRouteLy = Math.min(routeLy, 100000);
    const cap = s?.Carrier?.Capacity || 0, free = s?.Carrier?.FreeSpace || 0;
    const usedCapacity = cap > 0 ? Math.max(0, cap - free) : (s?.Carrier?.Cargo || 0);
    const fuel = Math.max(0, s?.Carrier?.Fuel || 0);
    const initialExtraMass = usedCapacity + fuel;
    const jumps = Math.ceil(clampedRouteLy / 500);
    let rem = clampedRouteLy, totalT = 0, simFuel = fuel;
    for (let i = 0; i < jumps; i++) {
      const leg = Math.min(500, rem);
      rem -= leg;
      const stepCost = Math.round(5 + (leg / 8) * (1 + (usedCapacity + simFuel) / 25000));
      totalT += stepCost;
      simFuel = Math.max(0, simFuel - stepCost);
    }
    let depotJumps = 0, depotFuel = fuel;
    while (depotFuel > 0) {
      const legCost = Math.round(5 + (500 / 8) * (1 + (usedCapacity + depotFuel) / 25000));
      if (depotFuel < legCost) break;
      depotFuel -= legCost;
      depotJumps++;
    }
    tritEl.textContent = formatText(
      state.flightTranslations.tritiumResult,
      jumps, formatCount(totalT), formatCount(fuel), depotJumps, formatCount(initialExtraMass)
    );
  } else {
    tritEl.textContent = state.flightTranslations.tritiumPrompt;
  }
}
export function renderSpansh(view) {
  if (!view) {
    console.error('Missing Spansh presentation received from server.');
    return;
  }
  const unifiedStations = Array.isArray(state.lastPayload && state.lastPayload.unifiedStations) ? state.lastPayload.unifiedStations : null;
  let renderKey = `${state.sectionLanguage || ''}|${view.Title || ''}|${view.Status || ''}|${view.Summary || ''}|${view.Updated || ''}|${view.SourceNote || ''}|${view.StationsTitle || ''}|${view.EmptyStations || ''}|`;
  if (unifiedStations) {
    renderKey += `U:${unifiedStations.length}|`;
    for (let i = 0; i < unifiedStations.length; i++) {
      const r = unifiedStations[i];
      renderKey += `${r.DisplayName || ''}:${r.Type || ''}:${r.BodyName || ''}:${r.ArrivalDistance || ''}:${r.ControllingFaction || ''}:${r.Economy || ''}:${r.Services || ''}:${r.DataSource || ''};`;
    }
  } else {
    const sts = Array.isArray(view.Stations) ? view.Stations : [];
    renderKey += `S:${sts.length}|`;
    for (let i = 0; i < sts.length; i++) {
      const r = sts[i];
      renderKey += `${r.Name || ''}:${r.Type || ''}:${r.BodyName || ''}:${r.ArrivalDistance || ''}:${r.ControllingFaction || ''};`;
    }
  }
  if (renderKey === state.lastSpanshRenderKey) return;
  state.lastSpanshRenderKey = renderKey;

  document.getElementById('spanshTitle').textContent = view.Title;
  document.getElementById('spanshStatus').textContent = view.Status;
  document.getElementById('spanshSummary').textContent = view.Summary;
  document.getElementById('spanshUpdated').textContent = view.Updated;
  document.getElementById('spanshUpdated').hidden = !view.Updated;
  document.getElementById('spanshSourceNote').textContent = view.SourceNote;
  document.getElementById('spanshStationsTitle').textContent = view.StationsTitle;

  const headerLabels = {
    body: view.BodyHeader,
    type: view.TypeHeader,
    arrival: view.ArrivalHeader,
    landable: view.LandableHeader,
    station: view.StationHeader,
    stationBody: view.StationBodyHeader,
    controllingFaction: view.FactionHeader
  };
  document.querySelectorAll('[data-spansh-key]').forEach(header => {
    header.textContent = headerLabels[header.dataset.spanshKey] || '';
    header.lang = state.sectionLanguage;
  });

  // Unified System Stations (Journal + Spansh + EDSM)
  const spanshSecEl = document.getElementById('spanshSection');
  if (unifiedStations) {
    if (unifiedStations.length > 0 && spanshSecEl) spanshSecEl.hidden = false;
    renderTableRows('spanshStationsTableBody', unifiedStations,
      ['DisplayName', 'Type', 'BodyName', 'ArrivalDistance', 'ControllingFaction', 'Economy', 'Services', 'DataSource'].map(f => row => row[f]),
      view.EmptyStations);
  } else {
    renderTableRows('spanshStationsTableBody', Array.isArray(view.Stations) ? view.Stations : [],
      [
        row => row.Name,
        row => row.Type,
        row => row.BodyName,
        row => row.ArrivalDistance,
        row => row.ControllingFaction,
        () => '—',
        () => '—',
        () => 'Spansh'
      ],
      view.EmptyStations);
  }
}

export function renderCarrier(view) {
  if (!view) {
    console.error('Missing carrier presentation received from server.');
    return;
  }
  const metricSig = m => m ? `${m.Title || ''}:${m.Left?.Value || ''}:${m.Right?.Value || ''}:${m.Percent ?? ''}` : '';
  const jumpList = Array.isArray(view.Jump) ? view.Jump : [];
  const rowList = Array.isArray(view.Rows) ? view.Rows : [];
  let renderKey = `${state.sectionLanguage || ''}|${view.Title || ''}|${view.Status || ''}|${view.HasCarrier ? 1 : 0}|${view.HasJump ? 1 : 0}|${view.JumpTitle || ''}|${view.FieldHeader || ''}|${view.ValueHeader || ''}|${metricSig(view.Space)}|${metricSig(view.Finance)}|${metricSig(view.Fuel)}|`;
  for (let i = 0; i < jumpList.length; i++) renderKey += `${jumpList[i].Label || ''}:${jumpList[i].Value || ''};`;
  renderKey += '|';
  for (let i = 0; i < rowList.length; i++) renderKey += `${rowList[i].Label || ''}:${rowList[i].Value || ''};`;
  if (renderKey === state.lastCarrierRenderKey) return;
  state.lastCarrierRenderKey = renderKey;
  document.getElementById('carrierTitle').textContent = view.Title;
  const status = document.getElementById('carrierStatus');
  status.textContent = view.Status;
  status.hidden = view.HasCarrier;
  document.getElementById('carrierFieldHeader').textContent = view.FieldHeader;
  document.getElementById('carrierValueHeader').textContent = view.ValueHeader;
  const cards = document.getElementById('carrierCards');
  cards.hidden = !view.HasCarrier;
  cards.replaceChildren();
  const addMetric = (parent, data, isFuel = false) => {
    const metric = document.createElement('div');
    metric.className = 'carrier-metric';
    const header = document.createElement('div');
    header.className = 'bar-header';
    const heading = document.createElement('span');
    heading.textContent = data.Title;
    const values = document.createElement('span');
    values.className = 'carrier-metric-values';
    values.textContent = `${data.Left.Value} / ${data.Right.Value}`;
    values.title = `${data.Left.Label}: ${data.Left.Value}; ${data.Right.Label}: ${data.Right.Value}`;
    values.setAttribute('aria-label', values.title);
    header.append(heading, values);
    metric.append(header);
    if (data.Percent != null) {
      const bar = document.createElement('div');
      bar.className = 'bar-track';
      bar.setAttribute('role', 'progressbar');
      bar.setAttribute('aria-valuemin', '0');
      bar.setAttribute('aria-valuemax', '100');
      bar.setAttribute('aria-valuenow', data.Percent);
      bar.setAttribute('aria-label', data.Title);
      const fill = document.createElement('div');
      fill.className = isFuel ? 'bar-fill fuel' : 'bar-fill';
      fill.style.width = `${Math.max(0, Math.min(100, data.Percent))}%`;
      bar.append(fill);
      metric.append(bar);
    }
    parent.append(metric);
  };
  if (view.HasCarrier) {
    const summary = document.createElement('div');
    summary.className = 'carrier-card carrier-metrics';
    addMetric(summary, view.Space);
    addMetric(summary, view.Finance);
    addMetric(summary, view.Fuel, true);
    cards.append(summary);
    if (view.HasJump) {
      const jump = document.createElement('div');
      jump.className = 'carrier-card carrier-jump';
      const heading = document.createElement('div');
      heading.className = 'carrier-card-title';
      heading.textContent = view.JumpTitle;
      jump.append(heading);
      view.Jump.forEach(row => {
        const line = document.createElement('div');
        const label = document.createElement('span');
        const value = document.createElement('span');
        line.className = 'carrier-card-row';
        label.className = 'carrier-card-label';
        value.className = 'carrier-card-value';
        label.textContent = row.Label + ': ';
        value.textContent = row.Value;
        line.append(label, value);
        jump.append(line);
      });
      cards.append(jump);
    }
  }
  document.getElementById('carrierTableContainer').hidden = view.Rows.length === 0;
  renderTableRows('carrierTableBody', view.Rows, [row => row.Label, row => row.Value], '');
}

export function renderWebTimedMacros(payload) {
  const stopBtn = document.getElementById('btnWebStopMacro');
  if (stopBtn) stopBtn.disabled = !payload.isMacroRunning;

  const actionSel = document.getElementById('webMacroActionSelect');
  if (actionSel) {
    let rawBindings = Array.isArray(payload.bindings) ? payload.bindings : [];
    let deckActionsKey = '';
    if (rawBindings.length === 0 && Array.isArray(payload.deckTabs)) {
      deckActionsKey = `${state.sectionLanguage || ''}|${payload.deckConfigRevision ?? ''}|${state.lastDeckRenderKey || ''}`;
      if (payload.deckConfigRevision !== undefined && state.renderSigs.get('webMacroDeckRev') === deckActionsKey && actionSel.options.length > 0) {
        rawBindings = [];
      } else {
        const byId = new Map();
        for (const tab of payload.deckTabs) {
          for (const btn of (tab.Buttons || [])) {
            if (btn.ActionId && !byId.has(btn.ActionId)) {
              byId.set(btn.ActionId, { ActionId: btn.ActionId, DisplayName: btn.Label || btn.ActionId });
            }
          }
        }
        rawBindings = [...byId.values()];
      }
    }
    if (rawBindings.length > 0) {
      const bSig = `${state.sectionLanguage}|` + rawBindings.map(b => `${b.ActionId || ''}:${b.DisplayName || ''}`).join('|');
      if (state.renderSigs.get('webMacroActions') !== bSig) {
        state.renderSigs.set('webMacroActions', bSig);
        const prev = actionSel.value;
        const sorted = [...rawBindings].sort((a, b) => (a.DisplayName || '').localeCompare(b.DisplayName || ''));
        actionSel.innerHTML = sorted.map(b => `<option value="${escapeHtml(b.ActionId || '')}">${escapeHtml(b.DisplayName || b.ActionId || '')}</option>`).join('');
        if (prev && sorted.some(b => (b.ActionId || '') === prev)) actionSel.value = prev;
      }
      if (deckActionsKey) state.renderSigs.set('webMacroDeckRev', deckActionsKey);
    }
  }

  const listEl = document.getElementById('webTimedMacrosList');
  if (!listEl) return;
  const macros = Array.isArray(payload.voiceMacros) ? payload.voiceMacros : [];
  let sig = `${macros.length}`;
  for (let i = 0; i < macros.length; i++) {
    const m = macros[i];
    sig += `|${m.triggerPhrase || m.TriggerPhrase || ''}:${m.steps || m.Steps || ''}`;
  }
  renderMemoized('webTimedMacrosList', sig, () => {
    listEl.innerHTML = macros.map((m, idx) => {
      const trig = String(m.triggerPhrase ?? m.TriggerPhrase ?? '').split(',')[0].trim() || `#${idx + 1}`;
      const steps = String(m.steps ?? m.Steps ?? '');
      return `<div style="display:inline-flex;gap:4px;align-items:center;">` +
        `<button type="button" class="deck-button" style="min-height:38px;padding:6px 12px;" data-action="run-timed-macro" data-steps="${escapeHtml(steps)}" title="${escapeHtml(steps)}">▶ ${escapeHtml(trig)}</button>` +
        `<button type="button" class="deck-button icon-action-btn" style="min-height:38px;min-width:38px;" data-action="delete-timed-macro" data-index="${idx}" title="🗑">🗑</button>` +
        `</div>`;
    }).join('');
  });
}

export function renderWebLogbookAndScreenshots(payload) {
  const entries = Array.isArray(payload.logbookEntries) ? payload.logbookEntries : [];
  const sel = document.getElementById('webLogbookEntrySelect');
  const preview = document.getElementById('webLogbookPreview');
  if (sel) {
    const sig = entries.map(e => `${e.id ?? e.Id}:${e.isAiNarrative ?? e.IsAiNarrative}`).join('|');
    if (state.renderSigs.get('webLogbookEntries') !== sig) {
      state.renderSigs.set('webLogbookEntries', sig);
      const prev = sel.value;
      sel.innerHTML = entries.map(e => {
        const eid = e.id ?? e.Id ?? '';
        const created = e.createdUtc ?? e.CreatedUtc ?? '';
        const ai = !!(e.isAiNarrative ?? e.IsAiNarrative);
        const title = e.title ?? e.Title ?? '';
        return `<option value="${escapeHtml(eid)}">${escapeHtml(created.slice(0, 16).replace('T', ' '))} · ${ai ? '✨ ' : ''}${escapeHtml(title)}</option>`;
      }).join('');
      if (prev && entries.some(e => (e.id ?? e.Id) === prev)) sel.value = prev;
      else if (entries.length > 0) sel.value = entries[0].id ?? entries[0].Id ?? '';
    }
    const active = entries.find(e => (e.id ?? e.Id) === sel.value) || entries[0];
    const nextMd = active ? (active.markdown ?? active.Markdown ?? '') : '';
    if (preview && document.activeElement !== preview && preview.value !== nextMd) {
      preview.value = nextMd;
    }
  }

  const recent = Array.isArray(payload.screenshotManager?.recent) ? payload.screenshotManager.recent : [];
  const statusEl = document.getElementById('webScreenshotsStatus');
  if (statusEl) {
    statusEl.textContent = recent.length === 0
      ? (state.operationsTranslations?.screenshotsEmptyStatus || 'No screenshots converted in this session yet.')
      : `${recent.length} · ${recent[0].outputFileName || recent[0].OutputFileName || ''}`;
  }
  const tbody = document.getElementById('webScreenshotsTableBody');
  if (tbody) {
    const emptyText = state.operationsTranslations?.screenshotsEmptyStatus || '0';
    const sig = `${state.sectionLanguage || ''}|${emptyText}|` + recent.map(s => `${s.outputFileName || s.OutputFileName}:${s.convertedBytes || s.ConvertedBytes}`).join('|');
    renderMemoized('webScreenshotsTableBody', sig, () => {
      renderTableRows('webScreenshotsTableBody', recent, [
        r => (r.timestampUtc || r.TimestampUtc || '').slice(11, 19),
        r => {
          const sys = r.systemName || r.SystemName || '';
          const body = r.bodyName || r.BodyName || '';
          return body ? `${sys} / ${body}` : sys;
        },
        r => r.outputFileName || r.OutputFileName || '',
        r => `${Math.round((r.convertedBytes ?? r.ConvertedBytes ?? 0) / 1024)} KB (-${r.savedPercent ?? r.SavedPercent ?? 0}%)`
      ], emptyText);
    });
  }
}


export function renderMarket(payload) {
  const items = payload.state.Market?.Items || [];
  const marketStatusEl = document.getElementById('marketStatus');
  if (marketStatusEl && marketStatusEl.textContent !== payload.operationsView.marketStatus) {
    marketStatusEl.textContent = payload.operationsView.marketStatus;
  }
  let mktCatSig = `${state.sectionLanguage || ''}|${items.length}`;
  for (let i = 0; i < items.length; i++) {
    const it = items[i];
    mktCatSig += `\u0002${marketCategoryKey(it)}:${it.DisplayCategory || ''}`;
  }
  if (state.renderSigs.get('marketCatIn') !== mktCatSig) {
    state.renderSigs.set('marketCatIn', mktCatSig);
    updateFilterCategories('marketCategoryFilter', items.map(item =>
      [marketCategoryKey(item), item.DisplayCategory]));
  }
  const rawSearch = document.getElementById('marketSearch').value.trim();
  const search = rawSearch ? rawSearch.toLocaleLowerCase(state.sectionLanguage) : '';
  const category = document.getElementById('marketCategoryFilter').value;
  const colonisationOnly = !!document.getElementById('marketColonisationOnly')?.checked;
  const marketFlags = payload.operationsView.marketFlags || [];
  const marketEmptyText = items.length ? state.operationsTranslations.filterNoMatches : state.operationsTranslations.marketEmpty;
  let marketSig = `${state.sectionLanguage}|${search}|${category}|${colonisationOnly ? 1 : 0}|${marketEmptyText}|`;
  let matchedCount = 0;
  for (let i = 0; i < items.length; i++) {
    const item = items[i];
    if (search && !((item.Name || '').toLocaleLowerCase(state.sectionLanguage).includes(search) ||
        (item.DisplayName || '').toLocaleLowerCase(state.sectionLanguage).includes(search))) continue;
    if (category && marketCategoryKey(item) !== category) continue;
    if (colonisationOnly && (item.ColonisationNeeded || 0) <= 0) continue;
    matchedCount++;
    marketSig += `${item.Name}:${item.DisplayName || ''}:${item.BuyPrice}:${item.SellPrice}:${item.MeanPrice || 0}:${item.Stock}:${item.StockBracket || 0}:${item.Demand || 0}:${item.DemandBracket || 0}:${item.ColonisationNeeded}:${marketFlags[i] || ''}|`;
  }
  const filterStatusText = formatText(state.operationsTranslations.filterCount, matchedCount, items.length);
  const filterStatusEl = document.getElementById('marketFilterStatus');
  if (filterStatusEl && filterStatusEl.textContent !== filterStatusText) {
    filterStatusEl.textContent = filterStatusText;
  }
  renderMemoized('marketTableBody', marketSig, () => {
    const filtered = [];
    for (let i = 0; i < items.length; i++) {
      const item = items[i];
      if (search && !((item.Name || '').toLocaleLowerCase(state.sectionLanguage).includes(search) ||
          (item.DisplayName || '').toLocaleLowerCase(state.sectionLanguage).includes(search))) continue;
      if (category && marketCategoryKey(item) !== category) continue;
      if (colonisationOnly && (item.ColonisationNeeded || 0) <= 0) continue;
      filtered.push({ item, index: i });
    }
    renderTableRows('marketTableBody', filtered, [
      row => row.item.DisplayName,
      row => row.item.DisplayCategory,
      row => `${formatCount(row.item.BuyPrice)} CR`,
      row => `${formatCount(row.item.SellPrice)} CR`,
      row => `${formatCount(row.item.MeanPrice)} CR`,
      row => formatCount(row.item.Stock),
      row => row.item.StockBracket > 0 ? row.item.StockBracket : '—',
      row => formatCount(row.item.Demand),
      row => row.item.DemandBracket > 0 ? row.item.DemandBracket : '—',
      row => row.item.ColonisationNeeded > 0 ? `🏗 ${formatCount(row.item.ColonisationNeeded)} t` : '—',
      row => marketFlags[row.index]
    ], marketEmptyText);
  });
  setSubTabBadge('inv-market', 'station', countTableBodyRows('marketTableBody'));
}

export function renderProfile(payload) {
  const inaraCard = document.getElementById('webInaraProfileCard');
  const inaraText = document.getElementById('webInaraProfileText');
  const inaraLink = document.getElementById('webInaraProfileLink');
  const ip = payload.state && payload.state.InaraProfile;
  const inaraOn = !!(payload.enabledIntegrations && payload.enabledIntegrations.inara);
  if (inaraCard && inaraText) {
    if (inaraOn && ip && ip.CommanderName) {
      const parts = [`INARA · ${ip.CommanderName}`];
      if (ip.SquadronName) parts.push(ip.SquadronRank ? `${ip.SquadronName} (${ip.SquadronRank})` : ip.SquadronName);
      if (ip.PreferredAllegiance) parts.push(ip.PreferredAllegiance);
      inaraText.textContent = parts.join('  ·  ');
      if (inaraLink) {
        const safeInara = safeHttpsUrl(ip.InaraUrl);
        inaraLink.href = safeInara || '#';
        inaraLink.hidden = !safeInara;
      }
      inaraCard.hidden = false;
    } else {
      inaraCard.hidden = true;
    }
  }
  const rows = payload.operationsView.profile;
  const profileStatusText = rows.length
    ? formatText(state.operationsTranslations.profileCount, rows.length) : state.operationsTranslations.profileWaiting;
  const profileStatusEl = document.getElementById('profileStatus');
  if (profileStatusEl && profileStatusEl.textContent !== profileStatusText) {
    profileStatusEl.textContent = profileStatusText;
  }
  let profCatSig = `${state.sectionLanguage || ''}|${rows.length}`;
  for (let i = 0; i < rows.length; i++) {
    const r = rows[i];
    profCatSig += `\u0002${filterCategoryKey(r.CategoryId)}:${r.Category || ''}`;
  }
  if (state.renderSigs.get('profileCatIn') !== profCatSig) {
    state.renderSigs.set('profileCatIn', profCatSig);
    updateFilterCategories('profileCategoryFilter', rows.map(row => [filterCategoryKey(row.CategoryId), row.Category]));
  }
  const rawSearch = document.getElementById('profileSearch').value.trim();
  const search = rawSearch ? rawSearch.toLocaleLowerCase(state.sectionLanguage) : '';
  const category = document.getElementById('profileCategoryFilter').value;
  const profEmptyText = rows.length ? state.operationsTranslations.filterNoMatches : state.operationsTranslations.profileEmpty;
  let profSig = `${state.sectionLanguage}|${search}|${category}|${profEmptyText}|`;
  let matchedCount = 0;
  for (let i = 0; i < rows.length; i++) {
    const row = rows[i];
    if (search && !((row.Category || '').toLocaleLowerCase(state.sectionLanguage).includes(search) ||
        (row.Name || '').toLocaleLowerCase(state.sectionLanguage).includes(search) ||
        (row.Value || '').toLocaleLowerCase(state.sectionLanguage).includes(search) ||
        (row.SearchName || '').toLocaleLowerCase(state.sectionLanguage).includes(search))) continue;
    if (category && filterCategoryKey(row.CategoryId) !== category) continue;
    matchedCount++;
    profSig += `${row.Category}:${row.Name}:${row.Value}|`;
  }
  const profFilterStatusText = formatText(state.operationsTranslations.filterCount, matchedCount, rows.length);
  const profFilterStatusEl = document.getElementById('profileFilterStatus');
  if (profFilterStatusEl && profFilterStatusEl.textContent !== profFilterStatusText) {
    profFilterStatusEl.textContent = profFilterStatusText;
  }
  renderMemoized('commanderProfileTableBody', profSig, () => {
    const filtered = [];
    for (let i = 0; i < rows.length; i++) {
      const row = rows[i];
      if (search && !((row.Category || '').toLocaleLowerCase(state.sectionLanguage).includes(search) ||
          (row.Name || '').toLocaleLowerCase(state.sectionLanguage).includes(search) ||
          (row.Value || '').toLocaleLowerCase(state.sectionLanguage).includes(search) ||
          (row.SearchName || '').toLocaleLowerCase(state.sectionLanguage).includes(search))) continue;
      if (category && filterCategoryKey(row.CategoryId) !== category) continue;
      filtered.push(row);
    }
    renderTableRows('commanderProfileTableBody', filtered, [
      item => item.Category, item => item.Name, item => item.Value
    ], profEmptyText);
  });

  const cp = payload.commanderProfiles;
  if (cp) {
    const sumEl = document.getElementById('webMultiCmdrSummary');
    if (sumEl) sumEl.textContent = cp.SummaryText ?? cp.summaryText ?? '';
    const selEl = document.getElementById('webCmdrSelect');
    if (selEl) {
      const list = Array.isArray(cp.Profiles ?? cp.profiles) ? (cp.Profiles ?? cp.profiles) : [];
      const activeFid = cp.ActiveFid ?? cp.activeFid ?? '';
      const cmdrSig = `${activeFid}|` + list.map(p => `${p.Fid || p.fid}:${p.CommanderName || p.commanderName}`).join('|');
      if (selEl.dataset.sig !== cmdrSig) {
        selEl.dataset.sig = cmdrSig;
        selEl.replaceChildren();
        for (const p of list) {
          const fid = p.Fid ?? p.fid ?? '';
          const cname = p.CommanderName ?? p.commanderName ?? fid;
          const opt = document.createElement('option');
          opt.value = fid;
          opt.textContent = `${cname} (${fid})`;
          if (fid === activeFid) opt.selected = true;
          selEl.appendChild(opt);
        }
      } else if (activeFid && selEl.value !== activeFid) {
        selEl.value = activeFid;
      }
    }
  }

  const fn = payload.fieldNotes;
  if (fn) {
    const fnSum = document.getElementById('webFieldNotesSummary');
    if (fnSum) fnSum.textContent = fn.SummaryText ?? fn.summaryText ?? '';
    const notes = Array.isArray(fn.Notes ?? fn.notes) ? (fn.Notes ?? fn.notes) : [];
    const fnSig = `${notes.length}|` + notes.map(n => `${n.Id || n.id}:${n.DateDisplay || n.dateDisplay || ''}:${n.LocationDisplay || n.locationDisplay}:${n.NoteText || n.noteText || ''}`).join('|');
    renderMemoized('webFieldNotesBody', fnSig, () => {
      const body = document.getElementById('webFieldNotesBody');
      if (!body) return;
      body.replaceChildren();
      for (const n of notes) {
        const tr = document.createElement('tr');
        const tdD = document.createElement('td'); tdD.textContent = n.DateDisplay ?? n.dateDisplay ?? '';
        const tdL = document.createElement('td'); tdL.textContent = n.LocationDisplay ?? n.locationDisplay ?? '';
        const tdT = document.createElement('td'); tdT.textContent = n.NoteText ?? n.noteText ?? '';
        const tdA = document.createElement('td');
        const btn = document.createElement('button');
        btn.type = 'button';
        btn.className = 'deck-button';
        btn.style.minHeight = '38px';
        btn.style.padding = '4px 10px';
        btn.dataset.action = 'delete-field-note';
        btn.dataset.arg = n.Id ?? n.id ?? '';
        btn.textContent = '🗑';
        tdA.appendChild(btn);
        tr.append(tdD, tdL, tdT, tdA);
        body.appendChild(tr);
      }
    });
  }
  setSubTabBadge('act-profile', 'stats', countTableBodyRows('commanderProfileTableBody'));
  setSubTabBadge('act-profile', 'notes', countTableBodyRows('webFieldNotesBody'));
}

export function renderMaterials(telemetryState) {
  const body = document.getElementById('materialsTableBody');
  const materials = telemetryState.MaterialsInventory || [];

  const text = state.materialTranslations;
  const matsStatusText = !telemetryState.HasMaterialsTelemetry
    ? text.waiting
    : materials.length === 0
      ? text.empty
      : formatText(text.inventory, materials.length);
  const matsStatusEl = document.getElementById('materialsStatus');
  if (matsStatusEl && matsStatusEl.textContent !== matsStatusText) {
    matsStatusEl.textContent = matsStatusText;
  }

  const rawSearch = document.getElementById('materialSearch').value.trim();
  const search = rawSearch ? rawSearch.toLocaleLowerCase() : '';
  const category = document.getElementById('materialCategoryFilter').value;
  const rarity = document.getElementById('materialRarityFilter').value;
  const rarityNum = rarity && rarity !== 'unknown' ? Number(rarity) : NaN;
  let matsSigBase = `${state.sectionLanguage}|${!!telemetryState.HasMaterialsTelemetry}|${search}|${category}|${rarity}|`;
  let matchedCount = 0;
  for (let i = 0; i < materials.length; i++) {
    const material = materials[i];
    if (search) {
      const name = `${material.DisplayName || ''} ${material.Name || ''}`.toLocaleLowerCase();
      if (!name.includes(search)) continue;
    }
    if (category && material.Category !== category) continue;
    if (rarity === 'unknown' && material.Grade != null) continue;
    if (rarity && rarity !== 'unknown' && Number(material.Grade) !== rarityNum) continue;
    matchedCount++;
    matsSigBase += `${material.Id}:${material.CountWithCapacityDisplay || material.Count}:${material.WishlistDisplay || ''}|`;
  }

  const matsFilterStatusText = formatText(text.filtered, matchedCount, materials.length);
  const matsFilterStatusEl = document.getElementById('materialsFilterStatus');
  if (matsFilterStatusEl && matsFilterStatusEl.textContent !== matsFilterStatusText) {
    matsFilterStatusEl.textContent = matsFilterStatusText;
  }

  const matsSig = `${matsSigBase}|sel:${state.webSelectedMaterialId || ''}`;
  renderMemoized('materialsTableBody', matsSig, () => {
    body.replaceChildren();
    const filtered = [];
    for (let i = 0; i < materials.length; i++) {
      const material = materials[i];
      if (search) {
        const name = `${material.DisplayName || ''} ${material.Name || ''}`.toLocaleLowerCase();
        if (!name.includes(search)) continue;
      }
      if (category && material.Category !== category) continue;
      if (rarity === 'unknown' && material.Grade != null) continue;
      if (rarity && rarity !== 'unknown' && Number(material.Grade) !== rarityNum) continue;
      filtered.push(material);
    }
    if (!telemetryState.HasMaterialsTelemetry || materials.length === 0 || filtered.length === 0) {
      const row = document.createElement('tr');
      const cell = document.createElement('td');
      cell.colSpan = 5;
      cell.textContent = !telemetryState.HasMaterialsTelemetry
        ? text.unavailable
        : materials.length === 0
          ? text.emptyInventory
          : text.noMatches;
      row.append(cell);
      body.append(row);
      return;
    }

    const categoryNames = new Map([
      ['En bruto', text.raw], ['Manufacturados', text.manufactured], ['Datos codificados', text.encoded]
    ]);
    filtered.forEach(material => {
      const row = document.createElement('tr');
      row.style.cursor = 'pointer';
      if (state.webSelectedMaterialId && material.Id === state.webSelectedMaterialId)
        row.classList.add('current-system');
      row.addEventListener('click', () => {
        state.webSelectedMaterialId = material.Id;
        state.renderSigs.set('materialsTableBody', `${matsSigBase}|sel:${material.Id}`);
        body.querySelectorAll('tr').forEach(r => r.classList.remove('current-system'));
        row.classList.add('current-system');
      });
      const values = [
        material.DisplayName,
        categoryNames.get(material.Category) ?? material.Category,
        [text.unclassified, text.veryCommon, text.common, text.standard, text.rare, text.veryRare][material.Grade] ?? text.unclassified,
        material.CountWithCapacityDisplay || material.Count,
        material.WishlistDisplay || '—'
      ];
      values.forEach(value => {
        const cell = document.createElement('td');
        cell.textContent = value ?? '';
        row.append(cell);
      });
      body.append(row);
    });
  });
  setSubTabBadge('inv-materials', 'inventory', countTableBodyRows('materialsTableBody'));
}

function syncDeckButtonsById(btnId, fallbackBtn) {
  state.lastDeckStateSig = '';
  document.querySelectorAll('button[data-deck-btn-id]').forEach(el => {
    if (el.dataset.deckBtnId === btnId) patchDeckButtonVisuals(el, el._deckBtn || fallbackBtn);
  });
}

function patchDeckButtonVisuals(button, b) {
  button._deckBtn = b;
  const confirmPending = (state.webDeckConfirmPending.get(b.Id) || 0) > Date.now();
  const safeAccent = isValidCssHexColor(b.AccentHex) ? b.AccentHex.trim() : '';
  const visSig = `${confirmPending ? 1 : 0}|${b.IsActive ? 1 : 0}|${safeAccent}|${b.FormattedBind || ''}`;
  if (button.dataset.deckVisSig === visSig) return;
  button.dataset.deckVisSig = visSig;
  if (confirmPending) {
    button.style.borderColor = '#EF4444';
    button.style.background = '';
    button.style.borderWidth = '2px';
  } else if (b.IsActive) {
    button.style.borderColor = '#22C55E';
    button.style.background = 'rgba(34,197,94,0.22)';
    button.style.borderWidth = '2px';
  } else if (safeAccent) {
    button.style.borderColor = safeAccent;
    button.style.background = '';
    button.style.borderWidth = '2px';
  } else {
    button.style.borderColor = '';
    button.style.background = '';
    button.style.borderWidth = '';
  }
  const titleSpan = button.querySelector('.deck-title');
  if (titleSpan) {
    titleSpan.textContent = confirmPending
      ? (state.deckTranslations?.confirmTapAgain || '⚠ TAP AGAIN')
      : (b.Label || b.ActionId);
  }
  const bindSpan = button.querySelector('.deck-bind');
  if (bindSpan) {
    bindSpan.textContent = b.IsActive ? `● ON · ${b.FormattedBind}` : b.FormattedBind;
    bindSpan.style.color = b.IsActive ? '#22C55E' : '';
  }
}

export function renderCustomDeckTabs(tabs) {
  const search = document.getElementById('deckSearch').value.trim().toLocaleLowerCase();
  const safeTabs = tabs || [];
  let layoutKey = `${state.sectionLanguage || ''}|customTabs|${search}|${safeTabs.length}`;
  let stateSig = `${state.webDeckConfirmPending.size}|`;
  for (let i = 0; i < safeTabs.length; i++) {
    const t = safeTabs[i];
    const btns = t.Buttons || [];
    layoutKey += `\u0001${t.Id || ''}:${t.Name || ''}:${t.Icon || ''}:${t.IsFavoritesTab ? 1 : 0}:${btns.length}`;
    for (let j = 0; j < btns.length; j++) {
      const b = btns[j];
      layoutKey += `\u0002${b.Id || ''}:${b.Label || ''}:${b.Icon || ''}:${b.ActionId || ''}:${b.FormattedBind || ''}:${b.AccentHex || ''}:${b.IsFavorite ? 1 : 0}:${b.RequireConfirmation ? 1 : 0}:${b.SizeScale ?? 1}`;
      stateSig += b.IsActive ? '1' : '0';
    }
  }
  const container = document.getElementById('deckContainer');
  if (layoutKey === state.lastDeckRenderKey) {
    if (state.webDeckConfirmPending.size === 0 && stateSig === state.lastDeckStateSig) return;
    state.lastDeckStateSig = stateSig;
    const activeById = new Map();
    for (const tab of safeTabs) {
      for (const b of (tab.Buttons || [])) activeById.set(b.Id, b);
    }
    container.querySelectorAll('button[data-deck-btn-id]').forEach(button => {
      const b = activeById.get(button.dataset.deckBtnId);
      if (b) patchDeckButtonVisuals(button, b);
    });
    return;
  }
  state.lastDeckRenderKey = layoutKey;
  state.lastDeckStateSig = stateSig;

  container.replaceChildren();
  const visibleConfirmIds = new Set();
  let renderedCount = 0;

  for (const tab of tabs) {
    const items = (tab.Buttons || []).filter(b =>
      !search || `${b.Label || ''} ${b.ActionId || ''} ${b.FormattedBind || ''} ${tab.Name || ''}`.toLocaleLowerCase().includes(search));
    if (items.length === 0 && search) continue;
    renderedCount++;

    const section = document.createElement('div');
    section.className = 'deck-category module-section';
    section.classList.toggle('active', state.activeSectionByTab.get('tab-deck') === tab.Id);
    section.dataset.sectionTitle = tab.Id;
    section.dataset.sectionLabel = tab.IsFavoritesTab ? `★ ${tab.Name}` : `${tab.Icon || '🎛'} ${tab.Name}`;
    const title = document.createElement('h4');
    title.textContent = section.dataset.sectionLabel;
    const grid = document.createElement('div');
    grid.style.display = 'flex';
    grid.style.flexWrap = 'wrap';
    grid.style.gap = '8px';

    for (const b of items) {
      visibleConfirmIds.add(b.Id);
      const scale = Math.max(0.5, Math.min(4.0, Number(b.SizeScale || 1.0)));
      const btnW = Math.max(88, Math.min(680, Math.round(156 * scale)));
      const btnH = Math.max(72, Math.min(185, Math.round(88 * (0.70 + scale * 0.30))));

      const button = document.createElement('button');
      button.className = 'deck-button';
      button.dataset.deckBtnId = b.Id;
      button.style.flex = `0 1 ${btnW}px`;
      button.style.minWidth = `${Math.min(btnW, 130)}px`;
      button.style.minHeight = `${btnH}px`;

      const iconSpan = document.createElement('span');
      iconSpan.className = 'deck-icon';
      iconSpan.textContent = `${b.Icon || '⚡'}${b.IsFavorite && !tab.IsFavoritesTab ? ' ★' : ''}${b.RequireConfirmation ? ' ⚠' : ''}`;
      const titleSpan = document.createElement('span');
      titleSpan.className = 'deck-title';
      titleSpan.textContent = b.Label || b.ActionId;
      const bindSpan = document.createElement('span');
      bindSpan.className = 'deck-bind';
      button.append(iconSpan, titleSpan, bindSpan);
      patchDeckButtonVisuals(button, b);

      button.addEventListener('click', () => {
        const curBtn = button._deckBtn || b;
        if (curBtn.RequireConfirmation) {
          const now = Date.now();
          const exp = state.webDeckConfirmPending.get(curBtn.Id) || 0;
          if (now > exp) {
            state.webDeckConfirmPending.set(curBtn.Id, now + 2500);
            syncDeckButtonsById(curBtn.Id, curBtn);
            const targetBtnId = curBtn.Id;
            setTimeout(() => {
              if ((state.webDeckConfirmPending.get(targetBtnId) || 0) <= Date.now()) {
                state.webDeckConfirmPending.delete(targetBtnId);
                syncDeckButtonsById(targetBtnId, curBtn);
              }
            }, 2600);
            return;
          }
          state.webDeckConfirmPending.delete(curBtn.Id);
          syncDeckButtonsById(curBtn.Id, curBtn);
        }
        sendCmd(curBtn.ActionId);
      });
      grid.append(button);
    }

    section.append(title, grid);
    container.append(section);
  }

  for (const key of state.webDeckConfirmPending.keys()) {
    if (!visibleConfirmIds.has(key)) state.webDeckConfirmPending.delete(key);
  }

  if (renderedCount === 0) {
    const card = document.createElement('div');
    card.className = 'hud-card module-section active';
    card.dataset.sectionTitle = 'Controles';
    card.dataset.sectionLabel = state.deckTranslations.emptyTitle;
    const title = document.createElement('h3');
    title.textContent = state.deckTranslations.emptyTitle;
    const message = document.createElement('p');
    message.style.color = 'var(--hud-muted)';
    message.textContent = search ? state.deckTranslations.noSearch : state.deckTranslations.noBindings;
    card.append(title, message);
    container.append(card);
  }
  if (document.getElementById('tab-deck')?.classList.contains('active')) {
    updateSectionTabs();
  }
}
