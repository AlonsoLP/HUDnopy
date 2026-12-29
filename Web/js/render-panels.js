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

export function renderCarrierTritium(s) {
  const routeLyEl = document.getElementById('webCarrierRouteLy');
  const tritEl = document.getElementById('webCarrierTritiumResult');
  if (!tritEl || !state.flightTranslations) return;
  const routeLy = parseFloat(routeLyEl?.value);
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
  const renderKey = JSON.stringify([state.sectionLanguage, view, unifiedStations]);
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
  const renderKey = JSON.stringify([state.sectionLanguage, view]);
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
    if (rawBindings.length === 0 && Array.isArray(payload.deckTabs)) {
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
    if (rawBindings.length > 0) {
      const bSig = `${state.sectionLanguage}|` + rawBindings.map(b => `${b.ActionId || ''}:${b.DisplayName || ''}`).join('|');
      if (state.renderSigs.get('webMacroActions') !== bSig) {
        state.renderSigs.set('webMacroActions', bSig);
        const prev = actionSel.value;
        const sorted = [...rawBindings].sort((a, b) => (a.DisplayName || '').localeCompare(b.DisplayName || ''));
        actionSel.innerHTML = sorted.map(b => `<option value="${escapeHtml(b.ActionId || '')}">${escapeHtml(b.DisplayName || b.ActionId || '')}</option>`).join('');
        if (prev && sorted.some(b => (b.ActionId || '') === prev)) actionSel.value = prev;
      }
    }
  }

  const listEl = document.getElementById('webTimedMacrosList');
  if (!listEl) return;
  const macros = Array.isArray(payload.voiceMacros) ? payload.voiceMacros : [];
  const sig = JSON.stringify(macros.map(m => [m.triggerPhrase || m.TriggerPhrase, m.steps || m.Steps]));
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
  document.getElementById('marketStatus').textContent = payload.operationsView.marketStatus;
  updateFilterCategories('marketCategoryFilter', items.map(item =>
    [marketCategoryKey(item), item.DisplayCategory]));
  const search = document.getElementById('marketSearch').value.trim().toLocaleLowerCase(state.sectionLanguage);
  const category = document.getElementById('marketCategoryFilter').value;
  const colonisationOnly = !!document.getElementById('marketColonisationOnly')?.checked;
  const filtered = items.map((item, index) => ({ item, index })).filter(({ item }) =>
    (!search || [item.Name, item.DisplayName].some(value => (value || '').toLocaleLowerCase(state.sectionLanguage).includes(search))) &&
    (!category || marketCategoryKey(item) === category) &&
    (!colonisationOnly || (item.ColonisationNeeded || 0) > 0));
  document.getElementById('marketFilterStatus').textContent =
    formatText(state.operationsTranslations.filterCount, filtered.length, items.length);
  const marketEmptyText = items.length ? state.operationsTranslations.filterNoMatches : state.operationsTranslations.marketEmpty;
  const marketSig = `${state.sectionLanguage}|${search}|${category}|${colonisationOnly ? 1 : 0}|${marketEmptyText}|` +
    filtered.map(({ item, index }) => `${item.Name}:${item.DisplayName || ''}:${item.BuyPrice}:${item.SellPrice}:${item.MeanPrice || 0}:${item.Stock}:${item.StockBracket || 0}:${item.Demand || 0}:${item.DemandBracket || 0}:${item.ColonisationNeeded}:${payload.operationsView.marketFlags?.[index] || ''}`).join('|');
  renderMemoized('marketTableBody', marketSig, () => {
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
      row => payload.operationsView.marketFlags[row.index]
    ], marketEmptyText);
  });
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
  document.getElementById('profileStatus').textContent = rows.length
    ? formatText(state.operationsTranslations.profileCount, rows.length) : state.operationsTranslations.profileWaiting;
  updateFilterCategories('profileCategoryFilter', rows.map(row => [filterCategoryKey(row.CategoryId), row.Category]));
  const search = document.getElementById('profileSearch').value.trim().toLocaleLowerCase(state.sectionLanguage);
  const category = document.getElementById('profileCategoryFilter').value;
  const filtered = rows.filter(row =>
    (!search || [row.Category, row.Name, row.Value, row.SearchName]
      .some(value => (value || '').toLocaleLowerCase(state.sectionLanguage).includes(search))) &&
    (!category || filterCategoryKey(row.CategoryId) === category));
  document.getElementById('profileFilterStatus').textContent =
    formatText(state.operationsTranslations.filterCount, filtered.length, rows.length);
  const profEmptyText = rows.length ? state.operationsTranslations.filterNoMatches : state.operationsTranslations.profileEmpty;
  const profSig = `${state.sectionLanguage}|${search}|${category}|${profEmptyText}|` +
    filtered.map(r => `${r.Category}:${r.Name}:${r.Value}`).join('|');
  renderMemoized('commanderProfileTableBody', profSig, () => {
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
}

export function renderMaterials(telemetryState) {
  const body = document.getElementById('materialsTableBody');
  const materials = telemetryState.MaterialsInventory || [];

  const text = state.materialTranslations;
  document.getElementById('materialsStatus').textContent = !telemetryState.HasMaterialsTelemetry
    ? text.waiting
    : materials.length === 0
      ? text.empty
      : formatText(text.inventory, materials.length);

  const search = document.getElementById('materialSearch').value.trim().toLocaleLowerCase();
  const category = document.getElementById('materialCategoryFilter').value;
  const rarity = document.getElementById('materialRarityFilter').value;
  const filtered = materials.filter(material => {
    const name = `${material.DisplayName || ''} ${material.Name || ''}`.toLocaleLowerCase();
    if (search && !name.includes(search))
      return false;
    if (category && material.Category !== category)
      return false;
    if (rarity === 'unknown' && material.Grade != null)
      return false;
    if (rarity && rarity !== 'unknown' && Number(material.Grade) !== Number(rarity))
      return false;
    return true;
  });

  document.getElementById('materialsFilterStatus').textContent =
    formatText(text.filtered, filtered.length, materials.length);

  const matsSigBase = `${state.sectionLanguage}|${!!telemetryState.HasMaterialsTelemetry}|${search}|${category}|${rarity}|` +
    filtered.map(m => `${m.Id}:${m.CountWithCapacityDisplay || m.Count}:${m.WishlistDisplay || ''}`).join('|');
  const matsSig = `${matsSigBase}|sel:${state.webSelectedMaterialId || ''}`;
  renderMemoized('materialsTableBody', matsSig, () => {
    body.replaceChildren();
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
}

function syncDeckButtonsById(btnId, fallbackBtn) {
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
  const layoutKey = JSON.stringify([
    state.sectionLanguage,
    'customTabs',
    search,
    (tabs || []).map(t => [
      t.Id, t.Name, t.Icon, !!t.IsFavoritesTab,
      (t.Buttons || []).map(b => [b.Id, b.Label, b.Icon, b.ActionId, b.FormattedBind, b.AccentHex, !!b.IsFavorite, !!b.RequireConfirmation, b.SizeScale])
    ])
  ]);
  const container = document.getElementById('deckContainer');
  if (layoutKey === state.lastDeckRenderKey) {
    const activeById = new Map();
    for (const tab of (tabs || [])) {
      for (const b of (tab.Buttons || [])) activeById.set(b.Id, b);
    }
    container.querySelectorAll('button[data-deck-btn-id]').forEach(button => {
      const b = activeById.get(button.dataset.deckBtnId);
      if (b) patchDeckButtonVisuals(button, b);
    });
    return;
  }
  state.lastDeckRenderKey = layoutKey;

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
