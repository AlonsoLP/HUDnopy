// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Web/js/render-core.js
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Core HUD telemetry state renderer, header modules, market/materials/profile tables, deck tabs, and status bar.
// -----------------------------------------------------------------------------

import { state } from './state.js';
import { copyWebQuickText, escapeHtml, filterCategoryKey, formatCount, formatText, isValidCssHexColor, marketCategoryKey, postWebJson, renderTableRows, safeHttpsUrl, statusHealthClass, updateFilterCategories, updateSectionTabs } from './utils.js';
import { sendCmd } from './ws.js';
import { renderWebAudioMixer, renderWebCockpitRadio } from './audio-radio.js';
import { refreshWebMicButtonsState, renderWebCovasProposalPopup } from './covas.js';
import { closeWebIssuesOverlay, closeWebServiceHealthOverlay, refreshWebJournalFiles, refreshWebServicesHealth, renderWebBoxelSurvey, renderWebGalpedia, renderWebShipLockerFilter } from './operations.js';
import { closeWebRowDetail, openWebHeaderModuleDetail, openWebStandaloneDetail, refreshWebRowDetailCovasButtonState } from './detail-popup.js';
import { buildAvionicsArcPath, renderWebAvionicsVisuals, renderWebExoRadar, renderWebRouteStarMap, renderWebSurfaceBookmarks, renderWebSystemMap, updateWebSurfaceGuidance } from './avionics-maps.js';

function renderMemoized(key, sig, fn) {
  if (state.renderSigs.get(key) === sig) return false;
  state.renderSigs.set(key, sig);
  fn();
  return true;
}

function applyNavigationMenuPosition(position) {
  const workspace = document.getElementById('workspace');
  if (!workspace) return;
  const allowedPositions = ['left', 'right', 'top', 'bottom'];
  const safePosition = allowedPositions.includes(position) ? position : 'left';
  workspace.classList.remove(...allowedPositions.map(value => `layout-${value}`));
  workspace.classList.add(`layout-${safePosition}`);
}

function showAlertToast(alert) {
  state.alertToastId = alert.Id;
  document.getElementById('alertToastTitle').textContent = alert.Title || state.inputTranslations.alertFallback;
  document.getElementById('alertToastMessage').textContent = alert.Message || '';
  const toast = document.getElementById('alertToast');
  const severity = ['information', 'warning', 'critical'][alert.Severity] || 'information';
  toast.className = `alert-${severity}`;
  toast.classList.add('show');
  clearTimeout(state.alertToastTimer);
  state.alertToastTimer = setTimeout(() => { toast.classList.remove('show'); state.alertToastId = null; }, state.webAlertToastDurationMs);
}

function renderAlerts(payload) {
  const alerts = payload.alerts || [];
  const activeAlerts = payload.activeAlerts || [];
  const bannerAlertIds = new Set(payload.bannerAlertIds || []);
  const toastSec = Number(payload.alertToastDurationSeconds);
  state.webAlertToastDurationMs = (Number.isFinite(toastSec) ? Math.min(15, Math.max(3, toastSec)) : 10) * 1000;

  const activeBanner = document.getElementById('activeAlertBanner');
  if (activeAlerts.length > 0) {
    const current = activeAlerts[0];
    state.activeAlertBannerTopId = current.Id || null;
    const severityName = ['information', 'warning', 'critical'][current.Severity] || 'information';
    activeBanner.className = `alert-${severityName}`;
    const args = activeAlerts.length === 1 ? [current.Title] : [activeAlerts.length, current.Title];
    const template = activeAlerts.length === 1 ? state.coreAlertTranslations.activeOne : state.coreAlertTranslations.activeMany;
    document.getElementById('activeAlertBannerTitle').textContent = formatText(template, ...args);
    document.getElementById('activeAlertBannerMessage').textContent = current.Message || '';
    activeBanner.hidden = false;
  } else {
    state.activeAlertBannerTopId = null;
    activeBanner.hidden = true;
  }

  const currentToast = alerts.find(alert => alert.Id === state.alertToastId);
  if (currentToast && document.getElementById('alertToast').classList.contains('show')) {
    document.getElementById('alertToastTitle').textContent = currentToast.Title || state.inputTranslations.alertFallback;
    document.getElementById('alertToastMessage').textContent = currentToast.Message;
  }

  const listSig = `${state.sectionLanguage || ''}|${alerts.length}|` +
    alerts.slice(0, 8).map(a => `${a.Id}:${a.Severity}:${a.Title}:${a.Message}`).join('|');
  renderMemoized('alertList', listSig, () => {
    const list = document.getElementById('alertList');
    list.replaceChildren();
    if (alerts.length === 0) {
      list.textContent = state.dashboardTranslations.noAlerts;
      return;
    }
    alerts.slice(0, 8).forEach(alert => {
      const item = document.createElement('div');
      const severity = ['information', 'warning', 'critical'][alert.Severity] || 'information';
      item.className = `alert-item alert-${severity}`;
      const heading = document.createElement('div');
      heading.className = 'alert-item-title';
      heading.textContent = alert.Title || state.inputTranslations.alertFallback;
      const time = document.createElement('span');
      time.className = 'alert-time';
      time.textContent = new Date(alert.Timestamp).toLocaleTimeString(state.sectionLanguage || undefined);
      heading.append(time);
      const message = document.createElement('div');
      message.className = 'alert-item-message';
      message.textContent = alert.Message || '';
      item.append(heading, message);
      list.append(item);
    });
  });

  alerts.slice(0, 8).forEach(alert => {
    if (!state.seenAlertIds.has(alert.Id)) {
      state.seenAlertIds.add(alert.Id);
      if (state.hasAlertSnapshot && alerts[0].Id === alert.Id && !bannerAlertIds.has(alert.AlertId))
        showAlertToast(alert);
    }
  });
  state.hasAlertSnapshot = true;
}

function renderCarrierTritium(s) {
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
    console.error('Falta la presentación de Spansh recibida del servidor.');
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

  const renderRows = (bodyId, items, fields, emptyText) => {
    const body = document.getElementById(bodyId);
    body.replaceChildren();
    if (!items.length) {
      const row = document.createElement('tr');
      const cell = document.createElement('td');
      cell.colSpan = fields.length;
      cell.textContent = emptyText;
      row.append(cell);
      body.append(row);
      return;
    }

    items.forEach(item => {
      const row = document.createElement('tr');
      fields.forEach(field => {
        const cell = document.createElement('td');
        const value = item[field];
        cell.textContent = value === null || value === undefined || value === '' ? '—' : String(value);
        row.append(cell);
      });
      body.append(row);
    });
  };

  // Unified System Stations (Journal + Spansh + EDSM)
  const spanshSecEl = document.getElementById('spanshSection');
  if (unifiedStations) {
    if (unifiedStations.length > 0 && spanshSecEl) spanshSecEl.hidden = false;
    renderRows('spanshStationsTableBody', unifiedStations,
      ['DisplayName', 'Type', 'BodyName', 'ArrivalDistance', 'ControllingFaction', 'Economy', 'Services', 'DataSource'], view.EmptyStations);
  } else {
    renderRows('spanshStationsTableBody', Array.isArray(view.Stations) ? view.Stations : [],
      ['Name', 'Type', 'BodyName', 'ArrivalDistance', 'ControllingFaction'], view.EmptyStations);
  }
}

export function renderCarrier(view) {
  if (!view) {
    console.error('Falta la presentación del portanaves recibida del servidor.');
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


export function buildHeaderMiniGaugeSvg(module) {
  const pct = Math.min(100, Math.max(0, Number(module.Percent) || 0));
  const track = 'rgba(138,150,168,0.22)';
  const pctHalo = 'paint-order="stroke" stroke="rgba(4,8,14,0.94)" stroke-width="2.6" stroke-linejoin="round"';
  if (module.GaugeKind === 'pips') {
    const rawParts = String(module.ModeTag || '0|0|0|SYS|ENG|WEP').split('|');
    const vals = rawParts.slice(0, 3).map(v => Math.min(4, Math.max(0, parseFloat(v) || 0)));
    const cols = [
      { lbl: rawParts[3] || 'SYS', val: vals[0] || 0, col: 'var(--hud-secondary)' },
      { lbl: rawParts[4] || 'ENG', val: vals[1] || 0, col: 'var(--hud-ok)' },
      { lbl: rawParts[5] || 'WEP', val: vals[2] || 0, col: 'var(--hud-accent)' }
    ];
    let bars = '';
    cols.forEach((col, c) => {
      const colX = 4 + c * 20;
      for (let slot = 0; slot < 4; slot++) {
        const fill = Math.min(1, Math.max(0, col.val - slot));
        const sy = 25.5 - slot * 7.5;
        bars += `<rect x="${colX}" y="${sy}" width="14" height="5.5" rx="1.2" fill="rgba(138,150,168,0.16)" stroke="rgba(138,150,168,0.3)" stroke-width="0.6" />`;
        if (fill > 0.05) {
          const fillH = 5.5 * fill;
          const fillY = sy + (5.5 - fillH);
          bars += `<rect x="${colX}" y="${fillY.toFixed(1)}" width="14" height="${fillH.toFixed(1)}" rx="1.2" fill="${col.col}" fill-opacity="0.92" />`;
        }
      }
      bars += `<text x="${colX + 7}" y="41.5" text-anchor="middle" fill="var(--hud-muted)" font-family="Consolas,monospace" font-size="7.5" font-weight="700">${escapeHtml(col.lbl)}</text>`;
    });
    return `<svg viewBox="0 0 62 44" width="62" height="44" aria-hidden="true" style="display:block;">${bars}</svg>`;
  }
  let inner = '';
  if (module.GaugeKind === 'hullShield') {
    const shdUp = Boolean(module.SecondaryActive);
    const shdCol = shdUp ? 'var(--hud-secondary)' : 'var(--hud-danger)';
    const hullCol = pct <= 30 ? 'var(--hud-danger)' : (pct <= 65 ? 'var(--hud-accent)' : 'var(--hud-ok)');
    const silD = module.ModeTag === 'SRV'
      ? 'M 15,25 L 18,18 L 26,18 L 29,25 Z M 14,26 L 17,26 L 17,28 L 14,28 Z M 27,26 L 30,26 L 30,28 L 27,28 Z'
      : module.ModeTag === 'FOOT'
        ? 'M 22,15 A 3,3 0 1 1 21.9,15 Z M 17,28 C 17,22 27,22 27,28 Z'
        : 'M 22,13 L 30,27 L 24.5,25.5 L 22,28 L 19.5,25.5 L 14,27 Z';
    inner =
      `<circle cx="22" cy="22" r="19.5" fill="none" stroke="${track}" stroke-width="2.5" />` +
      `<circle cx="22" cy="22" r="15.2" fill="none" stroke="${track}" stroke-width="3" />` +
      `<path d="${buildAvionicsArcPath(22, 22, 19.5, 210, 300)}" fill="none" stroke="${shdCol}" stroke-width="${shdUp ? 2.5 : 1.8}" stroke-linecap="round" ${shdUp ? '' : 'stroke-dasharray="2 2"'} />` +
      (pct > 0.5 ? `<path d="${buildAvionicsArcPath(22, 22, 15.2, 210, 300 * pct / 100)}" fill="none" stroke="${hullCol}" stroke-width="3" stroke-linecap="round" />` : '') +
      `<path d="${silD}" fill="var(--hud-accent)" fill-opacity="0.20" stroke="var(--hud-text)" stroke-opacity="0.28" stroke-width="0.65" />`;
  } else if (module.GaugeKind === 'fuel') {
    const fuelCol = pct <= 15 ? 'var(--hud-danger)' : (pct <= 35 ? 'var(--hud-accent)' : 'var(--hud-secondary)');
    const fuelIconD = 'M 22,12 C 22,12 29,19.5 29,23.5 A 7,7 0 1 1 15,23.5 C 15,19.5 22,12 22,12 Z';
    inner =
      `<path d="${buildAvionicsArcPath(22, 22, 17.5, 210, 300)}" fill="none" stroke="${track}" stroke-width="3.2" stroke-linecap="round" />` +
      (pct > 0.5 ? `<path d="${buildAvionicsArcPath(22, 22, 17.5, 210, 300 * pct / 100)}" fill="none" stroke="${fuelCol}" stroke-width="3.2" stroke-linecap="round" />` : '') +
      `<path d="${fuelIconD}" fill="${fuelCol}" fill-opacity="0.18" stroke="var(--hud-text)" stroke-opacity="0.26" stroke-width="0.65" />`;
  } else if (module.GaugeKind === 'cargo') {
    const cargoCol = pct >= 95 ? 'var(--hud-accent)' : 'var(--hud-ok)';
    const cargoIconD = 'M 22,13 L 29.5,17 L 29.5,26 L 22,30 L 14.5,26 L 14.5,17 Z M 14.5,17 L 22,21.5 L 29.5,17 M 22,21.5 L 22,30';
    inner =
      `<path d="${buildAvionicsArcPath(22, 22, 17.5, 210, 300)}" fill="none" stroke="${track}" stroke-width="3.2" stroke-linecap="round" />` +
      (pct > 0.5 ? `<path d="${buildAvionicsArcPath(22, 22, 17.5, 210, 300 * pct / 100)}" fill="none" stroke="${cargoCol}" stroke-width="3.2" stroke-linecap="round" />` : '') +
      `<path d="${cargoIconD}" fill="${cargoCol}" fill-opacity="0.18" stroke="var(--hud-text)" stroke-opacity="0.26" stroke-width="0.65" />`;
  }
  return `<svg viewBox="0 0 44 44" width="44" height="44" aria-hidden="true" style="display:block;">` +
    inner +
    `<text x="22" y="25.5" text-anchor="middle" fill="var(--hud-text)" ${pctHalo} font-family="Consolas,monospace" font-size="9.5" font-weight="900">${Math.round(pct)}%</text>` +
    `</svg>`;
}

export function renderHeaderModules(modules) {
  const enabledModules = modules.filter(item => item.Enabled);
  const renderKey = JSON.stringify(enabledModules);
  if (renderKey === state.lastHeaderModulesKey) return;
  state.lastHeaderModulesKey = renderKey;
  const telemetry = document.getElementById('headerTelemetry');
  telemetry.replaceChildren();
  for (const module of enabledModules) {
    if (module.GaugeKind === 'hullShield' || module.GaugeKind === 'fuel' || module.GaugeKind === 'cargo' || module.GaugeKind === 'pips') {
      const pill = document.createElement('div');
      pill.className = 'telemetry-pill telemetry-gauge-pill';
      pill.title = `${module.Label}: ${module.Value}`;
      pill.setAttribute('aria-label', `${module.Label}: ${module.Value}`);
      pill.innerHTML = buildHeaderMiniGaugeSvg(module);
      pill.onclick = () => openWebHeaderModuleDetail(module);
      telemetry.append(pill);
      continue;
    }
    const pill = document.createElement('div');
    pill.className = 'telemetry-pill';
    const label = document.createElement('span');
    label.className = 'lbl';
    label.textContent = module.Label;
    const value = document.createElement('span');
    value.className = 'val';
    value.textContent = module.Value;
    pill.append(label, value);
    pill.onclick = () => openWebHeaderModuleDetail(module);
    telemetry.append(pill);
  }
}


export function dismissActiveAlertBanner() {
  if (!state.activeAlertBannerTopId) return;
  const id = state.activeAlertBannerTopId;
  postWebJson('/api/alerts/dismiss', { id }).catch(() => {});
}

export function renderState(payload) {
  state.lastPayload = payload;
  if (payload.sectionLanguage && payload.sectionLanguage !== state.sectionLanguage) {
    if (!payload.sectionTranslations || typeof payload.sectionTranslations !== 'object' || Array.isArray(payload.sectionTranslations)
      || !payload.navigationTranslations || typeof payload.navigationTranslations !== 'object' || Array.isArray(payload.navigationTranslations)
      || !payload.dashboardTranslations || typeof payload.dashboardTranslations !== 'object' || Array.isArray(payload.dashboardTranslations)
      || !payload.coreAlertTranslations || typeof payload.coreAlertTranslations !== 'object' || Array.isArray(payload.coreAlertTranslations)
      || !payload.tableHeaders || typeof payload.tableHeaders !== 'object' || Array.isArray(payload.tableHeaders)
      || !payload.materialTranslations || typeof payload.materialTranslations !== 'object' || Array.isArray(payload.materialTranslations)
      || !payload.flightTranslations || typeof payload.flightTranslations !== 'object' || Array.isArray(payload.flightTranslations)
      || !payload.operationsTranslations || typeof payload.operationsTranslations !== 'object' || Array.isArray(payload.operationsTranslations)
      || !payload.explorationTranslations || typeof payload.explorationTranslations !== 'object' || Array.isArray(payload.explorationTranslations)
      || !payload.inputTranslations || typeof payload.inputTranslations !== 'object' || Array.isArray(payload.inputTranslations)
      || !payload.deckTranslations || typeof payload.deckTranslations !== 'object' || Array.isArray(payload.deckTranslations)
      || !Array.isArray(payload.deckTabs)
      || !payload.languageSettings || typeof payload.languageSettings.partialWarning !== 'string') {
      console.error('Faltan las traducciones de navegación recibidas del servidor.');
      return;
    } else {
      state.sectionLanguage = payload.sectionLanguage;
      document.documentElement.lang = state.sectionLanguage;
      state.sectionTranslations = payload.sectionTranslations;
      state.dashboardTranslations = payload.dashboardTranslations;
      state.coreAlertTranslations = payload.coreAlertTranslations;
      state.materialTranslations = payload.materialTranslations;
      state.flightTranslations = payload.flightTranslations;
      state.operationsTranslations = payload.operationsTranslations;
      state.explorationTranslations = payload.explorationTranslations;
      state.inputTranslations = payload.inputTranslations;
      document.getElementById('connBadge').textContent = state.inputTranslations[state.connectionKey] || document.getElementById('connBadge').textContent;
      document.getElementById('sectionTabs').setAttribute('aria-label', state.inputTranslations.moduleSections);
      state.deckTranslations = payload.deckTranslations;
      const deckSearch = document.getElementById('deckSearch');
      deckSearch.placeholder = state.deckTranslations.search;
      deckSearch.setAttribute('aria-label', state.deckTranslations.search);
      document.querySelectorAll('[data-operations-key]').forEach(element => {
        const value = state.operationsTranslations[element.dataset.operationsKey];
        if (typeof value !== 'string' || !value) {
          console.error(`Falta la traducción de operaciones: ${element.dataset.operationsKey}`);
          return;
        }
        element.textContent = value;
        element.lang = state.sectionLanguage;
      });
      document.querySelectorAll('[data-operations-tooltip-key]').forEach(element => {
        const value = state.operationsTranslations[element.dataset.operationsTooltipKey];
        if (typeof value !== 'string' || !value) return;
        element.title = value;
        element.setAttribute('aria-label', value);
      });
      if (payload.uiTranslations) {
        document.querySelectorAll('[data-ui-key]').forEach(element => {
          const value = payload.uiTranslations[element.dataset.uiKey];
          if (typeof value === 'string' && value) {
            element.textContent = value;
            element.lang = state.sectionLanguage;
          }
        });
      }
      document.querySelectorAll('[data-flight-key]').forEach(element => {
        const value = state.flightTranslations[element.dataset.flightKey];
        if (typeof value !== 'string' || !value) {
          console.error(`Falta la traducción de vuelo: ${element.dataset.flightKey}`);
          return;
        }
        element.textContent = value;
        element.lang = state.sectionLanguage;
      });
      document.querySelectorAll('[data-flight-tooltip-key]').forEach(element => {
        const value = state.flightTranslations[element.dataset.flightTooltipKey];
        if (typeof value !== 'string' || !value) return;
        element.title = value;
        element.setAttribute('aria-label', value);
      });
      document.querySelectorAll('[data-flight-placeholder]').forEach(element => {
        const value = state.flightTranslations[element.dataset.flightPlaceholder];
        if (typeof value === 'string' && value) element.placeholder = value;
      });
      document.querySelectorAll('[data-operations-placeholder]').forEach(element => {
        const value = state.operationsTranslations[element.dataset.operationsPlaceholder];
        if (typeof value === 'string' && value) element.placeholder = value;
      });
      document.getElementById('materialsTitle').textContent = state.materialTranslations.title;
      for (const [prefix, searchKey] of [['market', 'marketSearch'], ['profile', 'profileSearch']]) {
        const search = document.getElementById(prefix + 'Search');
        search.placeholder = state.operationsTranslations[searchKey];
        search.setAttribute('aria-label', state.operationsTranslations[searchKey]);
        document.getElementById(prefix + 'CategoryFilter').setAttribute('aria-label', state.materialTranslations.categoryFilter);
      }
      const materialSearch = document.getElementById('materialSearch');
      materialSearch.placeholder = state.materialTranslations.searchPlaceholder;
      materialSearch.setAttribute('aria-label', state.materialTranslations.search);
      const categoryFilter = document.getElementById('materialCategoryFilter');
      categoryFilter.setAttribute('aria-label', state.materialTranslations.categoryFilter);
      ['allCategories', 'raw', 'manufactured', 'encoded'].forEach((key, index) => {
        categoryFilter.options[index].textContent = state.materialTranslations[key];
      });
      const rarityFilter = document.getElementById('materialRarityFilter');
      rarityFilter.setAttribute('aria-label', state.materialTranslations.rarityFilter);
      ['allRarities', 'veryCommon', 'common', 'standard', 'rare', 'veryRare', 'unclassified'].forEach((key, index) => {
        rarityFilter.options[index].textContent = index >= 1 && index <= 5
          ? `${state.materialTranslations[key]} (${index})` : state.materialTranslations[key];
      });
      document.querySelectorAll('th:not([data-spansh-key]):not([data-carrier-key]):not([data-ui-key]):not([data-flight-key]):not([data-ops-key])').forEach(header => {
        if (!header.dataset.translationKey) {
          const original = header.textContent.trim();
          if (!original || original === '#' || original === 'ID') return;
          console.error(`Falta la clave del encabezado de tabla: ${original}`);
          return;
        }
        const value = payload.tableHeaders[header.dataset.translationKey];
        if (typeof value !== 'string' || !value) {
          console.error(`Falta la traducción del encabezado: ${header.dataset.translationKey}`);
          return;
        }
        header.textContent = value;
        header.lang = state.sectionLanguage;
      });
      document.querySelectorAll('[data-deck-key]').forEach(element => {
        const value = state.deckTranslations?.[element.dataset.deckKey];
        if (typeof value !== 'string' || !value) return;
        element.textContent = value;
        element.lang = state.sectionLanguage;
      });
      const wishlistTargetEl = document.getElementById('webWishlistTarget');
      if (wishlistTargetEl && state.materialTranslations?.wishlistTargetTip)
        wishlistTargetEl.title = state.materialTranslations.wishlistTargetTip;
      const wishlistBtnEl = document.getElementById('btnWebToggleWishlist');
      if (wishlistBtnEl && state.materialTranslations?.wishlistToggle) {
        wishlistBtnEl.title = state.materialTranslations.wishlistToggle;
        wishlistBtnEl.setAttribute('aria-label', state.materialTranslations.wishlistToggle);
      }
      document.querySelectorAll('[data-dashboard-key]').forEach(element => {
        const value = state.dashboardTranslations[element.dataset.dashboardKey];
        if (typeof value !== 'string' || !value) {
          console.error(`Falta la traducción del panel: ${element.dataset.dashboardKey}`);
          return;
        }
        element.textContent = value;
        element.lang = state.sectionLanguage;
      });
      document.querySelectorAll('[data-dashboard-tooltip-key]').forEach(element => {
        const value = state.dashboardTranslations[element.dataset.dashboardTooltipKey];
        if (typeof value !== 'string' || !value) return;
        element.title = value;
        element.setAttribute('aria-label', value);
      });
      const warning = document.getElementById('languageWarning');
      warning.lang = state.sectionLanguage;
      warning.textContent = payload.languageSettings.partialWarning;
      warning.hidden = !payload.languageSettings.partialWarning;
      document.querySelectorAll('nav.tabs button[data-nav-key]').forEach(button => {
        const text = payload.navigationTranslations[button.dataset.navKey];
        if (!text || !text.label || !text.accessibleName || !text.tooltip) {
          console.error(`Falta la traducción de navegación: ${button.dataset.navKey}`);
          return;
        }
        button.querySelector('.nav-label').textContent = text.label;
        button.lang = state.sectionLanguage;
        button.title = text.tooltip;
        button.setAttribute('aria-label', text.accessibleName);
      });
      updateSectionTabs();
    }
  }
  if (!state.sectionLanguage || !state.dashboardTranslations || !state.operationsTranslations ||
      !state.flightTranslations || !state.coreAlertTranslations || !state.explorationTranslations ||
      !state.materialTranslations || !state.deckTranslations) {
    return;
  }
  applyNavigationMenuPosition(payload.navigationMenuPosition);
  document.body.classList.toggle('hide-nav-labels', payload.hideNavigationMenuText === true);
  renderAlerts(payload);
  const hasUnifiedStations = Array.isArray(payload.unifiedStations) && payload.unifiedStations.length > 0;
  document.getElementById('spanshSection').hidden = payload.spanshEnabled !== true && !hasUnifiedStations;
  if (payload.spanshEnabled === true || hasUnifiedStations) renderSpansh(payload.spanshView);
  renderCarrier(payload.carrierView);
  const s = payload.state;
  if (!s) return;
  const langKey = state.sectionLanguage;
  const operations = state.operationsTranslations;
  const view = payload.operationsView;
  if (!view) {
    console.error('Falta la presentación de operaciones recibida del servidor.');
    return;
  }
  const formatOperation = (key, ...args) => formatText(operations[key], ...args);

  if (isValidCssHexColor(s.ThemeAccentHex)) {
    const cleanAccent = s.ThemeAccentHex.trim();
    if (cleanAccent !== state.lastThemeAccent) {
      state.lastThemeAccent = cleanAccent;
      document.documentElement.style.setProperty('--hud-accent', cleanAccent);
      const themeMeta = document.getElementById('pwaThemeColor');
      if (themeMeta) themeMeta.setAttribute('content', cleanAccent);
    }
  }
  renderWebCockpitRadio(payload.radioStatus, payload.radioStations, payload.radioPresets, payload.radioOptions, payload.flightTranslations);
  renderWebAudioMixer(payload.audioMixer, payload.radioStatus, payload.radioStations);

  document.getElementById('onFootStatus').textContent = payload.onFootStatus;
  const telemetry = (value, fractionDigits, multiplier, unit) => value == null
    ? '---' : (value * multiplier).toLocaleString(state.sectionLanguage, { maximumFractionDigits: fractionDigits, useGrouping: false }) + unit;
  document.getElementById('onFootOxygen').textContent = telemetry(s.Oxygen, 1, 100, '%');
  document.getElementById('onFootHealth').textContent = telemetry(s.Health, 1, 100, '%');
  document.getElementById('onFootTemperature').textContent = telemetry(s.TemperatureKelvin, 2, 1, ' K');
  document.getElementById('onFootGravity').textContent = telemetry(s.Gravity, 2, 1, ' G');
  document.getElementById('onFootWeapon').textContent = s.SelectedWeapon || '---';
  document.getElementById('activeSuit').textContent = s.ActiveSuit || '---';
  document.getElementById('activeSuitLoadout').textContent = s.ActiveSuitLoadout || '---';

  const passengers = s.PassengerManifest || [];
  document.getElementById('passengerStatus').textContent = passengers.length
    ? formatOperation('passengersCount', passengers.length)
    : operations.passengersEmpty;
  const passSig = `${langKey}|${passengers.length}|` + passengers.map((p, i) => `${p.MissionId}:${p.Count}:${view.passengerTypes?.[i]}:${view.passengerExpiries?.[i]}`).join('|');
  renderMemoized('passengerTableBody', passSig, () => {
    renderTableRows('passengerTableBody', passengers, [
      (_, index) => view.passengerTypes[index],
      item => item.Count == null ? '—' : formatCount(item.Count),
      item => item.DestinationSystem,
      item => item.DestinationStation,
      (_, index) => view.passengerExpiries[index],
      item => item.MissionId
    ], operations.passengersEmpty);
  });

  const backpack = s.BackpackInventory || [];
  document.getElementById('backpackStatus').textContent = backpack.length
    ? formatOperation('backpackCount', backpack.length)
    : operations.backpackWaiting;
  state.lastUnifiedOnFoot = Array.isArray(payload.unifiedOnFoot) ? payload.unifiedOnFoot : [];

  renderMarket(payload);

  document.getElementById('outfittingStatus').textContent = view.outfittingStatus;
  const outfitItems = s.Outfitting?.Items || [];
  const outfitSig = `${langKey}|${s.Outfitting?.Timestamp || ''}|${s.Outfitting?.StationName || ''}|${outfitItems.length}|${operations.outfittingEmpty}`;
  renderMemoized('outfittingTableBody', outfitSig, () => {
    renderTableRows('outfittingTableBody', outfitItems, [
      item => item.Id,
      item => item.DisplayName,
      item => `${formatCount(item.BuyPrice)} CR`
    ], operations.outfittingEmpty);
  });

  document.getElementById('shipyardStatus').textContent = view.shipyardStatus;
  const shipyardItems = s.Shipyard?.Items || [];
  const shipyardSig = `${langKey}|${s.Shipyard?.Timestamp || ''}|${s.Shipyard?.StationName || ''}|${shipyardItems.length}|${operations.shipyardEmpty}`;
  renderMemoized('shipyardTableBody', shipyardSig, () => {
    renderTableRows('shipyardTableBody', shipyardItems, [
      item => item.DisplayName,
      item => `${formatCount(item.ShipPrice)} CR`
    ], operations.shipyardEmpty);
  });

  renderProfile(payload);

  const colonisation = s.Colonisation || {};
  document.getElementById('colonisationStatus').textContent = view.constructionStatus;
  document.getElementById('colonisationProgress').textContent = view.constructionProgress;
  const ravenSt = document.getElementById('webRavenStatus');
  if (ravenSt) {
    const rc = payload.ravenColonial;
    if (rc && rc.enabled && rc.status) {
      ravenSt.textContent = rc.buildId ? `[${rc.buildId}] ${rc.status}` : rc.status;
      ravenSt.hidden = false;
    } else {
      ravenSt.hidden = true;
    }
  }
  const colResList = colonisation.Resources || [];
  const colSig = `${langKey}|${operations.resourcesEmpty}|` + colResList.map(r => `${r.DisplayName}:${r.RequiredAmount}:${r.ProvidedAmount}:${r.StockHoldingDisplay || ''}:${r.NetToBuyAmount}:${r.Payment}`).join('|');
  renderMemoized('colonisationTableBody', colSig, () => {
    renderTableRows('colonisationTableBody', colResList, [
      item => item.DisplayName,
      item => formatCount(item.RequiredAmount),
      item => formatCount(item.ProvidedAmount),
      item => item.StockHoldingDisplay || '—',
      item => formatCount(item.NetToBuyAmount ?? Math.max(0, (item.RequiredAmount || 0) - (item.ProvidedAmount || 0))),
      item => `${formatCount(item.Payment)} CR`
    ], operations.resourcesEmpty);
  });

  // Full v0.2.0 Desktop <-> Web parity rendering
  if (payload.appVersion) {
    document.title = `HUDnopy v${payload.appVersion} // MFD WEB HUD`;
  }
  const padBanner = document.getElementById('webLandingPadBanner');
  if (padBanner) {
    if (payload.landingPad) {
      const lp = payload.landingPad;
      padBanner.innerHTML = '';
      const title = document.createElement('div');
      title.textContent = `🛬 ${(lp.station || 'STARPORT').toUpperCase()} — ${lp.guidance}`;
      const bay = document.createElement('div');
      bay.style.cssText = 'font-family:Consolas,monospace;color:var(--hud-secondary);font-size:0.84rem;margin-top:4px;';
      bay.textContent = lp.bayIndicator || '';
      padBanner.appendChild(title);
      padBanner.appendChild(bay);
      padBanner.hidden = false;
    } else {
      padBanner.hidden = true;
    }
  }

  // Galaxy Server Status + Last BGS Tick
  const gs = payload.galaxyStatus || {};
  const gsLine = document.getElementById('webGalaxyStatusLine');
  const bgsLine = document.getElementById('webBgsTickInfo');
  const serverMsg = gs.ServerMessage || '---';
  let tickShort = '---';
  let tickFull = (state.flightTranslations && state.flightTranslations.bgsTickUnavailable) || '---';
  if (gs.LastBgsTickUtc) {
    const tickDate = new Date(gs.LastBgsTickUtc);
    if (!isNaN(tickDate.getTime())) {
      const diffMin = Math.max(0, Math.floor((Date.now() - tickDate.getTime()) / 60000));
      const elapsed = diffMin >= 60 ? `${Math.floor(diffMin / 60)}h ${String(diffMin % 60).padStart(2, '0')}m` : `${diffMin}m`;
      const utcStr = tickDate.toISOString().slice(0, 16).replace('T', ' ');
      const localStr = tickDate.toLocaleTimeString(state.sectionLanguage || undefined, { hour: '2-digit', minute: '2-digit' });
      tickShort = `${localStr} (${elapsed})`;
      tickFull = (state.flightTranslations && state.flightTranslations.bgsTickInfo)
        ? formatText(state.flightTranslations.bgsTickInfo, utcStr, localStr, elapsed)
        : `${utcStr} UTC (${localStr} · ${elapsed})`;
    }
  }
  if (gsLine) {
    gsLine.textContent = (state.flightTranslations && state.flightTranslations.galaxyServerStatus)
      ? formatText(state.flightTranslations.galaxyServerStatus, serverMsg, tickShort)
      : `Elite Servers: ${serverMsg} · BGS Tick: ${tickShort}`;
  }
  if (bgsLine) bgsLine.textContent = tickFull;

  // EDSY / Coriolis ship loadout links
  const loadoutRow = document.getElementById('webLoadoutExportRow');
  if (loadoutRow) {
    const links = payload.loadoutLinks;
    if (links && (links.edsyUrl || links.coriolisUrl)) {
      const edsy = document.getElementById('webEdsyLink');
      const cor = document.getElementById('webCoriolisLink');
      const safeEdsy = safeHttpsUrl(links.edsyUrl);
      const safeCor = safeHttpsUrl(links.coriolisUrl);
      if (edsy) { edsy.href = safeEdsy || '#'; edsy.hidden = !safeEdsy; }
      if (cor) { cor.href = safeCor || '#'; cor.hidden = !safeCor; }
      loadoutRow.hidden = !(safeEdsy || safeCor);
    } else {
      loadoutRow.hidden = true;
    }
  }

  // Carrier countdown, financial runway & cAPI cargo
  const fcCountdown = document.getElementById('webCarrierCountdown');
  if (fcCountdown) {
    const depRaw = s.Carrier && s.Carrier.DepartureTime;
    if (depRaw) {
      const remSec = Math.floor((new Date(depRaw).getTime() - Date.now()) / 1000);
      if (remSec > 0) {
        const m = Math.floor(remSec / 60);
        const sec = remSec % 60;
        fcCountdown.textContent = `⏱ T-${String(m).padStart(2, '0')}:${String(sec).padStart(2, '0')}`;
        fcCountdown.hidden = false;
      } else {
        fcCountdown.hidden = true;
      }
    } else {
      fcCountdown.hidden = true;
    }
  }
  const fcRunway = document.getElementById('webCarrierUpkeepRunway');
  if (fcRunway) {
    const bal = s.Carrier && s.Carrier.Balance;
    if (bal && bal > 0) {
      const wksBase = Math.floor(bal / 5000000);
      const wksTyp = Math.floor(bal / 15000000);
      const mosTyp = (wksTyp / 4.345).toFixed(1);
      fcRunway.textContent = (state.flightTranslations && state.flightTranslations.carrierUpkeepRunway)
        ? formatText(state.flightTranslations.carrierUpkeepRunway, formatCount(wksBase), formatCount(wksTyp), mosTyp)
        : `~${wksBase} wks (5M/wk) · ~${wksTyp} wks / ${mosTyp} mos (15M/wk)`;
    } else {
      fcRunway.textContent = '';
    }
  }
  const fcCargoSec = document.getElementById('webCarrierCargoSection');
  const unifiedCarrier = Array.isArray(payload.unifiedCarrierInventory) ? payload.unifiedCarrierInventory : [];
  if (fcCargoSec) {
    fcCargoSec.hidden = unifiedCarrier.length === 0;
    if (unifiedCarrier.length > 0) {
      const fcCargoSig = `${langKey}|` + unifiedCarrier.map(c => `${c.Commodity}:${c.StockDisplay}:${c.MarketSummary}:${c.OrderQuantityDisplay}`).join('|');
      renderMemoized('webCarrierCargoTableBody', fcCargoSig, () => {
        renderTableRows('webCarrierCargoTableBody', unifiedCarrier, [
          item => item.Commodity,
          item => item.StockDisplay || '—',
          item => item.MarketSummary || '—',
          item => item.OrderType || '—',
          item => item.OrderQuantityDisplay || '—',
          item => item.OriginSystem || '—',
          item => item.DataSource || 'Cargo'
        ], '');
      });
    }
  }
  const fcServicesSec = document.getElementById('webCarrierServicesSection');
  const fcServicesText = document.getElementById('webCarrierServicesText');
  const fcServices = Array.isArray(s.CarrierServices) ? s.CarrierServices : [];
  if (fcServicesSec && fcServicesText) {
    fcServicesSec.hidden = fcServices.length === 0;
    if (fcServices.length > 0) fcServicesText.textContent = fcServices.join(' · ');
  }
  // EDSM Discovery Badge + Inara Deep Link
  const edsmCard = document.getElementById('webEdsmDiscoveryCard');
  const edsmBadge = document.getElementById('webEdsmDiscoveryBadge');
  const inaraLink = document.getElementById('webInaraSystemLink');
  if (edsmCard && edsmBadge) {
    const disc = s.EdsmDiscoveryIntel;
    const inaraUrl = payload.inaraSystemUrl || '';
    if (disc && disc.SystemName) {
      edsmBadge.textContent = disc.DiscoveryBadge || '';
      edsmBadge.style.color = disc.IsKnownInEdsm ? 'var(--hud-secondary)' : 'var(--hud-ok)';
    } else {
      edsmBadge.textContent = '';
    }
    const safeInara = safeHttpsUrl(inaraUrl);
    if (inaraLink) {
      inaraLink.href = safeInara || '#';
      inaraLink.hidden = !safeInara;
    }
    edsmCard.hidden = !edsmBadge.textContent && !safeInara;
  }
  const galpediaCard = document.getElementById('webGalpediaCard');
  if (galpediaCard) {
    galpediaCard.hidden = !(payload.enabledIntegrations && payload.enabledIntegrations.galpedia);
  }
  renderWebGalpedia(payload);
  // Opt-in visibility for Ardent Market & EDAstro DSSA
  const ardentSec = document.getElementById('webArdentMarketSection');
  if (ardentSec) {
    ardentSec.hidden = !(payload.enabledIntegrations && payload.enabledIntegrations.ardentMarketApi);
  }
  const dssaBtn = document.getElementById('btnWebNearestDssa');
  if (dssaBtn) {
    dssaBtn.hidden = !(payload.enabledIntegrations && payload.enabledIntegrations.edastroDssa);
  }
  // EliteBGS refresh button visibility (merged into unified #webBgsCard)
  const bgsRefreshBtn = document.getElementById('btnWebRefreshEliteBgs');
  const bgsWatchItems = Array.isArray(s.WatchedBgsFactions) ? s.WatchedBgsFactions : [];
  const bgsEnabled = !!(payload.enabledIntegrations && payload.enabledIntegrations.eliteBgsWatchlist);
  if (bgsRefreshBtn) {
    bgsRefreshBtn.hidden = !bgsEnabled && bgsWatchItems.length === 0;
  }
  const factionSearchBox = document.getElementById('webFactionSearchBox');
  if (factionSearchBox) {
    factionSearchBox.hidden = !(payload.enabledIntegrations && payload.enabledIntegrations.spanshFactionsDump);
  }
  const savingsBadge = document.getElementById('webAiSavingsBadge');
  if (savingsBadge && payload.aiMetrics) {
    savingsBadge.textContent = formatText(
      state.operationsTranslations?.covasSavingsBadge || '⚡ 0-token: {0} · LLM: {1}',
      payload.aiMetrics.zeroTokenResponses || 0,
      payload.aiMetrics.llmTurns || 0
    );
  }
  const profileBadge = document.getElementById('webAiProfileBadge');
  if (profileBadge) {
    const prof = payload.activeCovasProfile;
    const profEnabled = !!(prof && (prof.enabled ?? prof.Enabled));
    profileBadge.textContent = profEnabled
      ? `🧭 ${String(prof.roleKey ?? prof.RoleKey ?? '').toUpperCase()} (${prof.personality ?? prof.Personality ?? ''}/${prof.voiceDspMode ?? prof.VoiceDspMode ?? ''})`
      : '';
  }
  // Editable system note & surface bookmarks sync
  const noteInput = document.getElementById('webSystemNoteInput');
  if (noteInput && document.activeElement !== noteInput) {
    noteInput.value = s.CurrentSystemNote || '';
  }
  if (Array.isArray(payload.surfaceBookmarks)) {
    renderWebSurfaceBookmarks(payload.surfaceBookmarks);
  }

  // Cargo instant sell value + colonisation cross-reference
  const cargoProfitEl = document.getElementById('webCargoTradeProfit');
  if (cargoProfitEl) {
    const cargoList = Array.isArray(s.CargoInventory) ? s.CargoInventory : [];
    const marketItems = (s.Market && Array.isArray(s.Market.Items)) ? s.Market.Items : [];
    const notes = [];
    if (cargoList.length > 0 && marketItems.length > 0) {
      let totalSell = 0, totalProfit = 0;
      for (const c of cargoList) {
        const m = marketItems.find(x => (x.DisplayName || '').toLowerCase() === (c.Name || '').toLowerCase() || (x.Name || '').toLowerCase() === (c.Name || '').toLowerCase());
        if (m && m.SellPrice > 0) {
          totalSell += m.SellPrice * c.Count;
          if (m.MeanPrice > 0 && m.SellPrice > m.MeanPrice) totalProfit += (m.SellPrice - m.MeanPrice) * c.Count;
        }
      }
      if (totalSell > 0) {
        notes.push((operations && operations.cargoMarketSummary)
          ? formatText(operations.cargoMarketSummary, formatCount(totalSell), formatCount(totalProfit), '')
          : `${formatCount(totalSell)} CR (+${formatCount(totalProfit)} CR)`);
      }
    }
    const colRes = (s.Colonisation && Array.isArray(s.Colonisation.Resources)) ? s.Colonisation.Resources : [];
    if (cargoList.length > 0 && colRes.length > 0) {
      const matches = cargoList
        .filter(c => colRes.some(r => r.RequiredAmount > r.ProvidedAmount && (r.DisplayName || '').toLowerCase() === (c.Name || '').toLowerCase()))
        .map(c => `${c.Name} (${c.Count} t)`);
      if (matches.length > 0) {
        notes.push((operations && operations.cargoColonisationMatches)
          ? formatText(operations.cargoColonisationMatches, matches.join(', '))
          : `★ ${matches.join(', ')}`);
      }
    }
    cargoProfitEl.textContent = notes.join('  |  ');
    cargoProfitEl.hidden = notes.length === 0;
  }

  // Missions grouped by system + missing cargo warning
  const mGroupEl = document.getElementById('webMissionsGrouped');
  const mWarnEl = document.getElementById('webMissionsCargoWarning');
  if (mGroupEl && mWarnEl) {
    const missions = Array.isArray(s.ActiveMissions) ? s.ActiveMissions : [];
    const bySys = new Map();
    const reqByComm = new Map();
    for (const m of missions) {
      if (m.DestinationSystem) {
        const k = m.DestinationSystem;
        const prev = bySys.get(k) || { count: 0, cr: 0, tons: 0 };
        prev.count++;
        prev.cr += m.Reward || 0;
        if (m.Commodity && m.Count) prev.tons += m.Count;
        bySys.set(k, prev);
      }
      if (m.Commodity && m.Count > 0 && m.PassengerMission !== true) {
        const ck = m.Commodity.trim().toLowerCase();
        const prev = reqByComm.get(ck) || { name: m.Commodity.trim(), req: 0 };
        prev.req += m.Count;
        reqByComm.set(ck, prev);
      }
    }
    if (bySys.size > 0) {
      const parts = [...bySys.entries()].sort((a, b) => b[1].count - a[1].count).slice(0, 5)
        .map(([sys, v]) => `${sys} (${v.count} · ${v.cr >= 1e6 ? (v.cr / 1e6).toFixed(1) + 'M CR' : formatCount(v.cr) + ' CR'}${v.tons > 0 ? ' · ' + v.tons + ' t' : ''})`);
      mGroupEl.textContent = (operations && operations.missionsBySystem)
        ? formatText(operations.missionsBySystem, parts.join('  |  '))
        : parts.join('  |  ');
      mGroupEl.hidden = false;
    } else {
      mGroupEl.hidden = true;
    }
    const cargoList = Array.isArray(s.CargoInventory) ? s.CargoInventory : [];
    const missing = [];
    for (const [, info] of reqByComm) {
      const carried = cargoList.filter(c => (c.Name || '').trim().toLowerCase() === info.name.toLowerCase()).reduce((acc, c) => acc + (c.Count || 0), 0);
      if (carried < info.req) missing.push(`${info.name} (${carried}/${info.req} t)`);
    }
    if (missing.length > 0) {
      mWarnEl.textContent = (operations && operations.missionsMissingCargo)
        ? formatText(operations.missionsMissingCargo, missing.slice(0, 4).join(', '))
        : `⚠ ${missing.slice(0, 4).join(', ')}`;
      mWarnEl.hidden = false;
    } else {
      mWarnEl.hidden = true;
    }
  }

  // Engineering Wishlist (live + interactive blueprint planner)
  const wishRows = Array.isArray(payload.engineeringWishlist) ? payload.engineeringWishlist : [];
  const bpSel = document.getElementById('webEngineeringBlueprint');
  if (bpSel && Array.isArray(payload.engineeringCatalog)) {
    const bpSig = `${langKey}|` + payload.engineeringCatalog.map(b => `${b.Id || b.id || ''}:${b.DisplayName || b.displayName || ''}`).join('|');
    if (bpSig !== state.renderSigs.get('webEngineeringBlueprint')) {
      state.renderSigs.set('webEngineeringBlueprint', bpSig);
      const prevVal = bpSel.value;
      bpSel.innerHTML = payload.engineeringCatalog.map(b => `<option value="${escapeHtml(b.Id || b.id || '')}">${escapeHtml(b.DisplayName || b.displayName || '')}</option>`).join('');
      if (prevVal && [...bpSel.options].some(o => o.value === prevVal)) bpSel.value = prevVal;
    }
  }
  const wishSig = `${langKey}|` + wishRows.map(r => `${r.MaterialName}:${r.Required}:${r.Owned}:${r.StatusDisplay}`).join('|');
  renderMemoized('webWishlistTableBody', wishSig, () => {
    renderTableRows('webWishlistTableBody', wishRows, [
      r => r.MaterialName,
      r => r.TraderCategory || r.Category,
      r => formatCount(r.Required),
      r => formatCount(r.Owned),
      r => r.StatusDisplay
    ], '');
  });

  // Mining filter sync
  const mTargetsEl = document.getElementById('webMiningTargets');
  if (mTargetsEl && document.activeElement !== mTargetsEl && typeof payload.miningTargets === 'string') {
    mTargetsEl.value = payload.miningTargets;
  }
  const mPctEl = document.getElementById('webMiningMinPercent');
  if (mPctEl && document.activeElement !== mPctEl && typeof payload.miningMinPercent === 'number') {
    mPctEl.value = String(payload.miningMinPercent);
  }
  const mCoresEl = document.getElementById('webMiningTargetCores');
  if (mCoresEl && document.activeElement !== mCoresEl && typeof payload.miningTargetCores === 'string') {
    mCoresEl.value = payload.miningTargetCores;
  }

  // Market colonisation summary
  const mktColEl = document.getElementById('webMarketColonisationSummary');
  if (mktColEl) {
    const mktItems = (s.Market && Array.isArray(s.Market.Items)) ? s.Market.Items : [];
    const colMatches = mktItems
      .filter(m => (m.ColonisationNeeded > 0 || m.IsColonisationResource) && m.Stock > 0)
      .sort((a, b) => (b.ColonisationNeeded || 0) - (a.ColonisationNeeded || 0))
      .slice(0, 6);
    if (colMatches.length > 0) {
      mktColEl.textContent = formatText(state.operationsTranslations.marketColonisationMatch || '★ Colonisation supplies in stock ({0}): {1}', colMatches.length, colMatches.map(m => `${m.DisplayName}: ${formatCount(m.ColonisationNeeded || m.Stock)} t`).join(' · '));
      mktColEl.hidden = false;
    } else {
      mktColEl.hidden = true;
    }
  }

  // Frontier cAPI Stored Ships, Community Goals & Dashboard summary
  const ships = Array.isArray(s.StoredShips) ? s.StoredShips : [];
  const cgs = Array.isArray(s.CommunityGoals) ? s.CommunityGoals : [];
  const storedSec = document.getElementById('webStoredShipsSection');
  if (storedSec) {
    storedSec.hidden = ships.length === 0;
    if (ships.length > 0) {
      const shipsSig = `${langKey}|` + ships.map(x => `${x.ShipType}:${x.ShipName || ''}:${x.StarSystem || ''}:${x.StationName || ''}:${x.ValueDisplay || x.Value}`).join('|');
      renderMemoized('webStoredShipsTableBody', shipsSig, () => {
        renderTableRows('webStoredShipsTableBody', ships, [
          x => x.ShipType,
          x => x.ShipName || '---',
          x => x.StarSystem || '---',
          x => x.StationName || '---',
          x => x.ValueDisplay || `${formatCount(x.Value)} CR`
        ], '');
      });
    }
  }
  const storedModsSec = document.getElementById('webStoredModulesSection');
  const storedMods = Array.isArray(s.StoredModules) ? s.StoredModules : [];
  if (storedModsSec) {
    storedModsSec.hidden = storedMods.length === 0;
    if (storedMods.length > 0) {
      const modsSig = `${langKey}|` + storedMods.map(m => `${m.DisplayName || m.Name}:${m.Engineering || ''}:${m.StarSystem || ''}:${m.StationName || ''}:${m.PriceDisplay || ''}`).join('|');
      renderMemoized('webStoredModulesTableBody', modsSig, () => {
        renderTableRows('webStoredModulesTableBody', storedMods, [
          m => m.DisplayName || m.Name,
          m => m.Engineering || '—',
          m => m.StarSystem || '---',
          m => m.StationName || '---',
          m => m.PriceDisplay || '—'
        ], '');
      });
    }
  }
  const cgSec = document.getElementById('webCommunityGoalsSection');
  if (cgSec) {
    cgSec.hidden = cgs.length === 0;
    if (cgs.length > 0) {
      const cgsSig = `${langKey}|` + cgs.map(g => `${g.Title}:${g.StarSystem || ''}:${g.ProgressDisplay || g.CurrentTotal}:${g.ExpiryDisplay || ''}`).join('|');
      renderMemoized('webCommunityGoalsTableBody', cgsSig, () => {
        renderTableRows('webCommunityGoalsTableBody', cgs, [
          g => g.Title,
          g => g.StarSystem || '---',
          g => g.StationName || '---',
          g => g.ProgressDisplay || formatCount(g.CurrentTotal),
          g => g.ExpiryDisplay || '---'
        ], '');
      });
    }
  }
  const capiCard = document.getElementById('webCapiSummaryCard');
  const capiBody = document.getElementById('webCapiSummary');
  if (capiCard && capiBody) {
    if (ships.length > 0 || cgs.length > 0) {
      const parts = [];
      if (ships.length > 0) parts.push(`Stored Ships: ${ships.length} (${ships.slice(0, 4).map(x => x.ShipType + (x.StarSystem ? ' @ ' + x.StarSystem : '')).join(', ')})`);
      if (cgs.length > 0) parts.push(`Community Goals: ${cgs.map(g => `${g.Title} [${g.StarSystem}]`).join(' · ')}`);
      capiBody.textContent = parts.join('  |  ');
      capiCard.hidden = false;
    } else {
      capiCard.hidden = true;
    }
  }

  renderWebBottomStatusBar(payload);
  renderWebAvionicsVisuals(payload);

  // GalNet News (tab-activity -> galnet)
  const galnetTbody = document.getElementById('webGalnetTableBody');
  const galnetBodyEl = document.getElementById('webGalnetBody');
  const articles = Array.isArray(payload.galnetArticles) ? payload.galnetArticles : [];
  if (articles.length === 0 || state.selectedGalnetIndex >= articles.length) {
    state.selectedGalnetIndex = 0;
  }
  if (galnetTbody) {
    const galnetArticlesSig = `${langKey}|` + articles.map(a => `${a.Date || ''}:${a.Title || ''}:${(a.Body || '').length}`).join('|');
    const fullGalnetSig = `${galnetArticlesSig}|${state.selectedGalnetIndex}`;
    renderMemoized('webGalnetTableBody', fullGalnetSig, () => {
      galnetTbody.replaceChildren();
      if (articles.length === 0) {
        const tr = document.createElement('tr');
        const td = document.createElement('td');
        td.colSpan = 2;
        td.style.color = 'var(--hud-muted)';
        td.textContent = '---';
        tr.appendChild(td);
        galnetTbody.appendChild(tr);
        if (galnetBodyEl) galnetBodyEl.textContent = '';
      } else {
        articles.forEach((art, idx) => {
          const tr = document.createElement('tr');
          tr.style.cursor = 'pointer';
          tr.dataset.body = art.Body || '';
          tr.dataset.title = art.Title || '';
          tr.classList.toggle('current-system', idx === state.selectedGalnetIndex);
          tr.onclick = () => {
            state.selectedGalnetIndex = idx;
            state.renderSigs.set('webGalnetTableBody', `${galnetArticlesSig}|${idx}`);
            galnetTbody.querySelectorAll('tr').forEach((row, rowIdx) => row.classList.toggle('current-system', rowIdx === idx));
            if (galnetBodyEl) galnetBodyEl.textContent = `${art.Title}\n(${art.Date})\n\n${art.Body || ''}`;
          };
          const tdDate = document.createElement('td');
          tdDate.textContent = art.Date || '';
          const tdTitle = document.createElement('td');
          tdTitle.textContent = art.Title || '';
          tr.appendChild(tdDate);
          tr.appendChild(tdTitle);
          galnetTbody.appendChild(tr);
          if (idx === state.selectedGalnetIndex && galnetBodyEl) {
            galnetBodyEl.textContent = `${art.Title}\n(${art.Date})\n\n${art.Body || ''}`;
          }
        });
      }
    });
  }

  if (isValidCssHexColor(s.ThemeSecondaryHex)) {
    document.documentElement.style.setProperty('--hud-secondary', s.ThemeSecondaryHex.trim());
  }

  const hasSessionData = s.CommanderName && s.CommanderName !== 'CMDR DESCONOCIDO';
  const text = state.dashboardTranslations;
  const shipName = !hasSessionData && s.ShipName === 'SIN SEÑAL' ? text.noSignal : (s.ShipName || '---');
  const oneDecimal = value => Number(value).toLocaleString(state.sectionLanguage, { minimumFractionDigits: 1, maximumFractionDigits: 1 });
  renderHeaderModules(payload.headerModules);
  document.getElementById('shipTitle').textContent = `${shipName} [${s.ShipIdent || '---'}]`;
  document.getElementById('shipSubHeader').textContent = `${s.ShipType || '---'} // ${text.profile}: ${payload.presetName || 'ED'}`;
  const modeLabel = s.IsGameDetected ? text.online : text.inactive;
  document.getElementById('modeBadge').textContent = modeLabel;
  document.getElementById('simBadge').textContent = modeLabel;
  document.getElementById('dashCommander').textContent = hasSessionData ? s.CommanderName : text.unknownCommander;
  document.getElementById('dashShip').textContent = `${shipName} [${s.ShipIdent || '---'}] · ${s.ShipType || '---'}`;
  document.getElementById('dashSystem').textContent = s.CurrentSystem || '---';
  document.getElementById('dashLocation').textContent = s.DestinationName
    ? `${text.destination}: ${s.DestinationName}`
    : s.StationName
      ? `${text.station}: ${s.StationName}`
      : s.BodyName
        ? `${text.body}: ${s.BodyName}`
        : hasSessionData ? text.deepSpace : '---';
  const waypoints = s.NavRoute || [];
  const currentWaypointIndex = waypoints.findIndex(waypoint => waypoint.IsCurrentSystem);
  const nextWaypoint = currentWaypointIndex >= 0
    ? waypoints[currentWaypointIndex + 1]
    : waypoints.find(waypoint => !waypoint.IsCurrentSystem);
  const remainingJumps = Math.max(0, waypoints.length - 1 - Math.max(0, currentWaypointIndex));
  document.getElementById('dashRoute').textContent = nextWaypoint
    ? `${nextWaypoint.StarSystem} · ${oneDecimal(nextWaypoint.StepDistanceLy)} ${text.lightYears} · ${text.remainingJumps}: ${remainingJumps}`
    : text.noNextJump;
  const recentEvents = view.journalEvents;
  document.getElementById('dashActivity').textContent = recentEvents.length > 0
    ? `${recentEvents[0].Timestamp} · ${recentEvents[0].EventType}: ${recentEvents[0].Summary}`
    : text.waitingEvents;

  document.getElementById('pipSys').textContent = s.HasStatusTelemetry ? oneDecimal(s.PipsSys) : '---';
  document.getElementById('pipEng').textContent = s.HasStatusTelemetry ? oneDecimal(s.PipsEng) : '---';
  document.getElementById('pipWep').textContent = s.HasStatusTelemetry ? oneDecimal(s.PipsWep) : '---';

  const copilotItems = [];
  if (s.JumpTargetSystem) {
    const starNote = s.JumpTargetIsHazardous
      ? state.flightTranslations.copilotJumpHazard
      : s.JumpTargetIsScoopable
        ? state.flightTranslations.copilotJumpScoopable
        : state.flightTranslations.copilotJumpNonScoopable;
    copilotItems.push(formatText(state.flightTranslations.copilotJumpTarget, s.JumpTargetSystem, s.JumpTargetStarClass || '', starNote));
  }
  if (typeof s.ApproachBodyGravityG === 'number' && s.ApproachBodyGravityG >= 1.5) {
    copilotItems.push(formatText(state.flightTranslations.copilotHighGravity, oneDecimal(s.ApproachBodyGravityG)));
  }
  if (s.HasLimpetController) {
    copilotItems.push(s.LimpetCount === 0
      ? state.flightTranslations.copilotNoLimpets
      : formatText(state.flightTranslations.copilotLimpets, s.LimpetCount));
  }
  if (typeof s.FsdHealthPercent === 'number') {
    if (s.FsdHealthPercent < 80)
      copilotItems.push(formatText(state.flightTranslations.copilotFsdWear, Math.round(s.FsdHealthPercent)));
    else if (s.IsFsdSupercharged)
      copilotItems.push(formatText(state.flightTranslations.copilotFsdSupercharged, Math.round(s.FsdHealthPercent)));
  }
  if (s.SupercruiseOverdriveActive) copilotItems.push(state.flightTranslations.copilotScoActive);
  if (!s.Docked && !s.Landed && !s.Supercruise && s.HasStatusTelemetry) {
    const blockers = [];
    if (s.LandingGearDown) blockers.push(state.flightTranslations.gear);
    if (s.CargoScoopDeployed) blockers.push(state.flightTranslations.scoop);
    if (s.HardpointsDeployed) blockers.push(state.flightTranslations.hardpoints);
    if (blockers.length > 0) copilotItems.push(formatText(state.flightTranslations.copilotBlockers, blockers.join(', ')));
  }
  document.getElementById('copilotTacticalStatus').textContent = copilotItems.length > 0
    ? copilotItems.join('  ·  ')
    : state.flightTranslations.copilotNominal;

  const targetBox = document.getElementById('webTargetCard');
  const target = s.CurrentTarget;
  if (target && target.Ship) {
    const rankPart = target.PilotRank ? ` [${target.PilotRank}]` : '';
    const pilotPart = target.PilotName ? ` · ${target.PilotName}${rankPart}` : '';
    document.getElementById('webTargetHeader').textContent = `${target.Ship}${pilotPart}`;
    const legal = target.IsWanted ? state.flightTranslations.targetWanted : (target.LegalStatus || state.flightTranslations.targetClean);
    const bountyPart = target.Bounty > 0 ? ` · ${formatText(state.flightTranslations.targetBounty, formatCount(target.Bounty))}` : '';
    const factionPart = target.Faction ? ` · ${target.Faction}` : '';
    const stEl = document.getElementById('webTargetStatus');
    stEl.textContent = `${legal}${bountyPart}${factionPart}`;
    stEl.style.color = target.IsWanted ? 'var(--hud-danger)' : 'var(--hud-text)';
    const shTxt = target.ShieldHealth != null ? `${oneDecimal(target.ShieldHealth)}%` : '—';
    const huTxt = target.HullHealth != null ? `${oneDecimal(target.HullHealth)}%` : '—';
    let vitals = formatText(state.flightTranslations.targetShieldHull, shTxt, huTxt);
    if (target.Subsystem) {
      const subH = target.SubsystemHealth != null ? `${oneDecimal(target.SubsystemHealth)}%` : '—';
      vitals += ` · ${formatText(state.flightTranslations.targetSubsystem, target.Subsystem, subH)}`;
    }
    document.getElementById('webTargetVitals').textContent = vitals;
    const badgeEl = document.getElementById('webTargetTacticalBadge');
    if (badgeEl) {
      const badges = [];
      if (t.IsMassacreTarget) badges.push('🎯 MASSACRE');
      const lk = payload.tacticalEncounters?.activeLookup;
      if (lk) {
        if (lk.WatchlistTag || lk.watchlistTag) badges.push(`🏷 ${String(lk.WatchlistTag || lk.watchlistTag).toUpperCase()}`);
        const inter = lk.InterdictionsByPilot ?? lk.interdictionsByPilot ?? 0;
        if (inter > 0) badges.push(`⚠ INTERDICTOR ×${inter}`);
        const seen = lk.TimesSeen ?? lk.timesSeen ?? 0;
        if (seen > 1) badges.push(`👁 ×${seen}`);
      }
      badgeEl.textContent = badges.join('  ·  ');
      badgeEl.hidden = badges.length === 0;
    }
    targetBox.hidden = false;
  } else {
    targetBox.hidden = true;
  }

  const vehicleBox = document.getElementById('vehicleTelemetryBox');
  if (s.InSRV || s.InFighter) {
    const vParts = [];
    if (s.InSRV) {
      vParts.push(state.flightTranslations.vehicleSrv);
      vParts.push(`${state.flightTranslations.srvHandbrake}: ${s.SrvHandbrake ? state.flightTranslations.active : state.flightTranslations.inactive}`);
      vParts.push(`${state.flightTranslations.srvDriveAssist}: ${s.SrvDriveAssist ? state.flightTranslations.active : state.flightTranslations.inactive}`);
      vParts.push(`${state.flightTranslations.srvTurret}: ${s.SrvUsingTurretView ? state.flightTranslations.active : (s.SrvTurretRetracted ? state.flightTranslations.srvRetracted : state.flightTranslations.inactive)}`);
      if (s.SrvHighBeam) vParts.push(state.flightTranslations.srvHighBeam);
    }
    if (s.InFighter) vParts.push(state.flightTranslations.vehicleFighter);
    document.getElementById('vehicleStatusText').textContent = vParts.join('  ·  ');
    vehicleBox.hidden = false;
  } else {
    vehicleBox.hidden = true;
  }

  const shipModules = s.ShipModules || [];
  const totalPower = shipModules.filter(m => m.On && m.PowerDrawMw > 0).reduce((a, m) => a + m.PowerDrawMw, 0);
  const byPrio = [1, 2, 3, 4, 5].map(p => {
    const pw = shipModules.filter(m => m.On && m.Priority === p && m.PowerDrawMw > 0).reduce((a, m) => a + m.PowerDrawMw, 0);
    return pw > 0 ? `P${p}: ${pw.toFixed(2)} MW (${totalPower > 0 ? Math.round(pw / totalPower * 100) : 0}%)` : null;
  }).filter(Boolean);
  document.getElementById('modulesPowerSummary').textContent = shipModules.length === 0
    ? state.flightTranslations.modulesWaiting
    : (byPrio.length > 0
      ? formatText(state.flightTranslations.modulesPowerSummary, totalPower.toFixed(2), byPrio.join(' · '))
      : formatText(state.flightTranslations.modulesCount, shipModules.length));
  const ammoList = shipModules.filter(m => m.AmmoInClip != null || m.AmmoInHopper != null).slice(0, 8).map(m => `${m.DisplayName}: ${m.AmmoDisplay}`);
  document.getElementById('modulesAmmoSummary').textContent = ammoList.length > 0
    ? formatText(state.flightTranslations.modulesAmmoSummary, ammoList.join(' · '))
    : '';
  const modsSig = `${langKey}|${state.flightTranslations.modulesWaiting}|` + shipModules.map(m => `${m.Slot}:${m.DisplayName}:${m.HealthDisplay}:${m.PriorityDisplay}:${m.PowerDisplay}:${m.AmmoDisplay}:${m.Engineering || ''}`).join('|');
  renderMemoized('shipModulesTableBody', modsSig, () => {
    renderTableRows('shipModulesTableBody', shipModules, [
      m => m.Slot, m => m.DisplayName, m => m.HealthDisplay, m => m.PriorityDisplay, m => m.PowerDisplay, m => m.AmmoDisplay, m => m.Engineering || '—'
    ], state.flightTranslations.modulesWaiting);
  });

  const shipLocker = s.ShipLockerInventory || [];
  document.getElementById('shipLockerStatus').textContent = shipLocker.length === 0
    ? operations.shipLockerWaiting
    : formatOperation('shipLockerCount', shipLocker.length);
  renderWebShipLockerFilter();

  const engineers = s.Engineers || [];
  document.getElementById('engineersStatus').textContent = engineers.length === 0
    ? operations.engineersWaiting
    : formatOperation('engineersCount', engineers.length);
  const engSig = `${langKey}|${operations.engineersWaiting}|` + engineers.map(e => `${e.Name}:${e.Progress || ''}:${e.RankDisplay || ''}`).join('|');
  renderMemoized('engineersTableBody', engSig, () => {
    renderTableRows('engineersTableBody', engineers, [
      e => e.Name, e => e.Progress || '—', e => e.RankDisplay || '—'
    ], operations.engineersWaiting);
  });

  const asteroid = s.LastProspectedAsteroid;
  document.getElementById('webProspectorSummary').textContent = asteroid
    ? `${asteroid.Timestamp} · ${asteroid.SummaryDisplay} (${oneDecimal(asteroid.Remaining)}%)`
    : operations.prospectorWaiting;
  const verdEl = document.getElementById('webProspectorVerdict');
  if (verdEl) {
    const ev = payload.prospectorEval;
    if (s.LastProspectedAsteroid && ev) {
      const code = ev.VerdictCode || ev.verdictCode || 'SKIP';
      const core = ev.MatchedCore || ev.matchedCore;
      const mats = ev.MaterialMatches || ev.materialMatches || [];
      verdEl.textContent = code === 'CORE'
        ? `★ CORE: ${core}`
        : code === 'JACKPOT'
          ? `★ ${mats.map(m => `${m.DisplayName || m.displayName} ${Number(m.Proportion ?? m.proportion ?? 0).toFixed(1)}% >= ${m.Threshold ?? m.threshold}%`).join(' · ')}`
          : code;
      verdEl.style.color = (ev.IsJackpot || ev.isJackpot) ? 'var(--hud-accent)' : ((ev.IsDepleted || ev.isDepleted) ? 'var(--hud-danger)' : 'var(--hud-muted)');
      verdEl.hidden = false;
    } else {
      verdEl.hidden = true;
    }
  }
  const mining = s.MiningSession || {};
  const nonLimpet = Math.max(0, (s.CargoUsed || 0) - (s.LimpetCount || 0));
  const fillPct = s.CargoCapacity > 0 ? Math.min(100, Math.round(nonLimpet * 100 / s.CargoCapacity)) : 0;
  document.getElementById('webMiningSessionStats').textContent = formatText(
    operations.miningSessionSummary,
    mining.TotalRefinedTons || 0, oneDecimal(mining.TonsPerHour || 0), mining.AsteroidsProspected || 0, fillPct
  );
  const refinedRows = mining.RefinedByMineral || [];
  const miningSig = `${langKey}|${operations.prospectorWaiting}|` + refinedRows.map(m => `${m.Mineral}:${m.Tons}`).join('|');
  renderMemoized('miningRefinedTableBody', miningSig, () => {
    renderTableRows('miningRefinedTableBody', refinedRows, [
      m => m.Mineral, m => formatCount(m.Tons)
    ], operations.prospectorWaiting);
  });

  const combat = s.CombatSession || {};
  document.getElementById('webCombatSessionStats').textContent = formatText(
    operations.combatSessionSummary,
    formatCount(combat.TotalKills || 0), formatCount(combat.PendingCredits || 0), formatCount(combat.CreditsPerHour || 0)
  );
  const combatFactions = combat.ByFaction || [];
  const combatFacSig = `${langKey}|${operations.massacreEmpty}|` + combatFactions.map(f => `${f.Faction}:${f.Kills}:${f.PendingCredits}`).join('|');
  renderMemoized('combatFactionsTableBody', combatFacSig, () => {
    renderTableRows('combatFactionsTableBody', combatFactions, [
      f => f.Faction, f => formatCount(f.Kills), f => `${formatCount(f.PendingCredits)} CR`
    ], operations.massacreEmpty);
  });
  const stacks = s.MassacreStacks || [];
  if (stacks.length === 0) {
    document.getElementById('webMassacreSummary').textContent = operations.massacreEmpty;
  } else {
    const totalM = stacks.reduce((a, m) => a + (m.MissionCount || 0), 0);
    const byTarget = {};
    stacks.forEach(m => {
      const k = (m.TargetFaction || '').toLowerCase();
      byTarget[k] = Math.max(byTarget[k] || 0, m.RequiredKills || 0);
    });
    const effKills = Object.values(byTarget).reduce((a, b) => a + b, 0);
    const totalR = stacks.reduce((a, m) => a + (m.TotalReward || 0), 0);
    document.getElementById('webMassacreSummary').textContent = formatText(
      operations.massacreSummary,
      formatCount(totalM), formatCount(effKills), formatCount(totalR)
    );
  }
  const stacksSig = `${langKey}|${operations.massacreEmpty}|` + stacks.map(m => `${m.IssuingFaction}:${m.TargetFaction}:${m.MissionCount}:${m.RequiredKills}:${m.TotalReward}`).join('|');
  renderMemoized('massacreStacksTableBody', stacksSig, () => {
    renderTableRows('massacreStacksTableBody', stacks, [
      m => m.IssuingFaction, m => m.TargetFaction, m => formatCount(m.MissionCount), m => formatCount(m.RequiredKills), m => `${formatCount(m.TotalReward)} CR`
    ], operations.massacreEmpty);
  });

  const encRecent = payload.tacticalEncounters?.recent || [];
  const encSig = `${langKey}|` + encRecent.map(e => `${e.PilotName}:${e.LastShip}:${e.TimesSeen}:${e.WatchlistTag}:${e.WatchlistNotes}`).join('|');
  renderMemoized('webTacticalEncountersBody', encSig, () => {
    renderTableRows('webTacticalEncountersBody', encRecent, [
      e => e.PilotName || '',
      e => e.LastShip || '—',
      e => formatCount(e.TimesSeen || 0),
      e => e.WatchlistTag || '—',
      e => e.WatchlistNotes || '—'
    ], '');
  });

  const sess = s.SessionStats || {};
  const netSign = (sess.NetCredits || 0) >= 0 ? '+' : '';
  const dashT = payload.dashboardTranslations || {};
  if (dashT.sessionStatsSummary) {
    document.getElementById('webSessionStatsSummary').textContent = formatText(
      dashT.sessionStatsSummary,
      `${netSign}${formatCount(sess.NetCredits || 0)}`,
      formatCount(sess.CreditsPerHour || 0),
      formatCount(sess.SystemsVisited || 0),
      oneDecimal(sess.TotalDistanceLy || 0),
      formatCount(sess.BodiesScanned || 0),
      formatCount(sess.OrganicsAnalysed || 0),
      formatCount(sess.MissionsCompleted || 0)
    );
  }

  const ledger = payload.sessionLedger;
  if (ledger) {
    const compEl = document.getElementById('webSessionLedgerComparison');
    if (compEl) {
      const avg = ledger.HistoricalAvgCreditsPerHour ?? ledger.historicalAvgCreditsPerHour ?? 0;
      const delta = ledger.DeltaVsAveragePercent ?? ledger.deltaVsAveragePercent;
      const histCount = (ledger.RecentSessions || ledger.recentSessions || []).length;
      const deltaStr = typeof delta === 'number' ? ` (${delta >= 0 ? '+' : ''}${delta.toFixed(1)}% vs avg ${formatCount(avg)} CR/h)` : '';
      compEl.textContent = `${formatCount(ledger.TotalNetCredits ?? ledger.totalNetCredits ?? 0)} CR · ${formatCount(ledger.TotalCreditsPerHour ?? ledger.totalCreditsPerHour ?? 0)} CR/h${deltaStr} · ${histCount} archived`;
    }
    const rareEl = document.getElementById('webSessionLedgerRareMats');
    if (rareEl) {
      const rareCount = ledger.RareMaterialsCollected ?? ledger.rareMaterialsCollected ?? 0;
      const rareTop = ledger.TopRareMaterials || ledger.topRareMaterials || [];
      rareEl.textContent = `★ G4/G5 Rare: ${rareCount} (${rareTop.join(', ')})`;
      rareEl.hidden = rareCount <= 0 && rareTop.length === 0;
    }
    const acts = ledger.Activities || ledger.activities || [];
    const ledgerSig = `${langKey}|` + acts.map(a => `${a.ActivityKey}:${a.NetCredits}:${a.CreditsPerHour}:${a.EventCount}`).join('|');
    renderMemoized('webSessionLedgerTableBody', ledgerSig, () => {
      renderTableRows('webSessionLedgerTableBody', acts, [
        a => a.ActivityLabel || a.activityLabel || '',
        a => a.NetCreditsDisplay || a.netCreditsDisplay || '0 CR',
        a => a.CreditsPerHourDisplay || a.creditsPerHourDisplay || '0 CR/h',
        a => formatCount(a.EventCount ?? a.eventCount ?? 0)
      ], '');
    });
  }

  const pwCard = document.getElementById('webPluginWidgetsCard');
  const pwHost = document.getElementById('webPluginWidgetsHost');
  if (pwCard && pwHost) {
    const pWidgets = payload.pluginWidgets || [];
    const pwSig = `${langKey}|` + pWidgets.map(w => `${w.PluginId || w.pluginId}:${w.Title || w.title}:${w.Body || w.body}`).join('|');
    if (pWidgets.length === 0) {
      pwCard.hidden = true;
      pwHost.replaceChildren();
    } else {
      pwCard.hidden = false;
      renderMemoized('webPluginWidgetsHost', pwSig, () => {
        const nodes = pWidgets.map(w => {
          const box = document.createElement('div');
          box.style.cssText = 'padding:6px 10px;border:1px solid #22FFFFFF;background:var(--hud-panel-alt);';
          const ttl = document.createElement('div');
          ttl.style.cssText = 'color:var(--hud-secondary);font-weight:700;font-size:0.8rem;';
          ttl.textContent = w.Title || w.title || '';
          const bdy = document.createElement('div');
          bdy.style.cssText = 'color:var(--hud-text);font-size:0.84rem;';
          bdy.textContent = w.Body || w.body || '';
          box.append(ttl, bdy);
          return box;
        });
        pwHost.replaceChildren(...nodes);
      });
    }
  }

  const rec = payload.flightRecorder;
  if (rec) {
    const recBtn = document.getElementById('btnWebRecorderToggle');
    if (recBtn) recBtn.textContent = (rec.IsRecording || rec.isRecording) ? '⏹ Stop Rec' : '⏺ Rec';
    const recTxt = document.getElementById('webRecorderStatusText');
    if (recTxt) recTxt.textContent = rec.StatusText || rec.statusText || 'Idle';
    const spdEl = document.getElementById('webReplaySpeedSelect');
    const spdVal = String(Math.round(rec.SpeedMultiplier ?? rec.speedMultiplier ?? 1));
    if (spdEl && document.activeElement !== spdEl && ['1', '2', '5'].includes(spdVal)) {
      spdEl.value = spdVal;
    }
  }

  const noteCard = document.getElementById('webSystemNoteCard');
  if (noteCard) {
    noteCard.hidden = false;
  }

  document.getElementById('webPowerplaySummary').textContent = s.PowerplaySummary
    ? formatText(state.flightTranslations.bgsPowerplay, s.PowerplaySummary)
    : state.flightTranslations.bgsNoPowerplay;
  const unifiedFactions = Array.isArray(payload.unifiedFactions) ? payload.unifiedFactions : (s.SystemFactions || []);
  const bgsSig = `${langKey}|${s.CurrentSystem || ''}|${state.flightTranslations.bgsNoPowerplay}|` + unifiedFactions.map(f => `${f.DisplayName || f.Name}:${f.InfluenceDisplay}:${f.FactionState}:${f.ReputationDisplay}:${f.DataSource}`).join('|');
  renderMemoized('webSystemFactionsTableBody', bgsSig, () => {
    renderTableRows('webSystemFactionsTableBody', unifiedFactions, [
      f => f.DisplayName || f.Name,
      f => f.InfluenceDisplay,
      f => f.FactionState || '—',
      f => f.SystemName || s.CurrentSystem || '—',
      f => f.Government || '—',
      f => f.ReputationDisplay || '—',
      f => f.ActiveStates || '—',
      f => f.PendingStates || '—',
      f => f.DataSource || 'Journal'
    ], state.flightTranslations.bgsNoPowerplay);
  });

  // BGS Watchlist & Post-Tick Deltas
  const bgsDeltaBox = document.getElementById('webBgsDeltasBox');
  const bgsDeltaPayload = payload.bgsWatchlistDeltas || {};
  const bgsDeltaItems = Array.isArray(bgsDeltaPayload.items) ? bgsDeltaPayload.items : [];
  const bgsDeltaChanges = Array.isArray(bgsDeltaPayload.recentChanges) ? bgsDeltaPayload.recentChanges : [];
  const showBgsDeltas = bgsEnabled || bgsDeltaItems.length > 0 || bgsDeltaChanges.length > 0;
  if (bgsDeltaBox) bgsDeltaBox.hidden = !showBgsDeltas;
  if (showBgsDeltas) {
    const changesEl = document.getElementById('webBgsRecentChanges');
    if (changesEl) {
      if (bgsDeltaChanges.length === 0) {
        changesEl.textContent = state.flightTranslations.bgsWatchNoChanges || '';
      } else {
        const latest = bgsDeltaChanges[0];
        const deltaStr = Number(latest.DeltaPercent || 0) > 0 ? `+${Number(latest.DeltaPercent).toFixed(1)}%` : `${Number(latest.DeltaPercent || 0).toFixed(1)}%`;
        changesEl.textContent = formatText(state.flightTranslations.bgsWatchLatestChange, latest.FactionName || '', latest.SystemName || '', deltaStr, latest.CurrentState || 'None');
      }
    }
    const deltaSig = `${langKey}|` + bgsDeltaItems.map(i => `${i.FactionName}:${i.SystemName}:${i.InfluenceDisplay}:${i.InfluenceDeltaDisplay}:${i.StateTransitionDisplay}`).join('|');
    renderMemoized('webBgsDeltasTableBody', deltaSig, () => {
      renderTableRows('webBgsDeltasTableBody', bgsDeltaItems, [
        i => i.FactionName || '—',
        i => i.SystemName || '—',
        i => i.InfluenceDisplay || '—',
        i => i.InfluenceDeltaDisplay || '—',
        i => i.StateTransitionDisplay || i.State || '—'
      ], state.flightTranslations.bgsWatchNoChanges);
    });
  }

  // Powerplay 2.0 Tactical
  const pp = payload.powerplayTactical;
  if (pp) {
    const ppPower = pp.PledgedPower || pp.pledgedPower || '';
    const ppRank = pp.Rank ?? pp.rank ?? 0;
    const ppTotal = pp.TotalMerits ?? pp.totalMerits ?? 0;
    const ppNext = pp.NextRankMerits ?? pp.nextRankMerits ?? 2000;
    const ppPct = pp.RankProgressPercent ?? pp.rankProgressPercent ?? 0;
    const ppSession = pp.SessionMerits ?? pp.sessionMerits ?? 0;
    const ppPerHr = pp.MeritsPerHour ?? pp.meritsPerHour ?? 0;
    const ppWeekly = pp.WeeklyCycleMerits ?? pp.weeklyCycleMerits ?? 0;
    const ppToNext = pp.MeritsToNextRank ?? pp.meritsToNextRank ?? 0;

    const rankEl = document.getElementById('webPowerplayRankSummary');
    if (rankEl) {
      rankEl.textContent = ppPower
        ? formatText(state.flightTranslations.ppRankSummary, ppPower, ppRank, ppTotal, ppNext, ppPct)
        : (state.flightTranslations.ppUnpledged || '');
    }
    const barEl = document.getElementById('webPowerplayRankBar');
    if (barEl) {
      const pct = Math.max(0, Math.min(100, Number(ppPct || 0)));
      barEl.style.width = `${pct}%`;
    }
    const rateEl = document.getElementById('webPowerplayMeritsRate');
    if (rateEl) {
      rateEl.textContent = formatText(state.flightTranslations.ppMeritsRate, ppSession, ppPerHr, ppWeekly, ppToNext);
    }
    const sysEl = document.getElementById('webPowerplaySystemRole');
    if (sysEl) {
      const sys = pp.CurrentSystem || pp.currentSystem || {};
      const ctrlPower = sys.ControllingPower || sys.controllingPower || '';
      const ppState = sys.PowerplayState || sys.powerplayState || '';
      const sysName = sys.SystemName || sys.systemName || '—';
      const role = sys.TacticalRole || sys.tacticalRole || 'neutral';
      const rawCtrlPct = sys.ControlProgressPercent ?? sys.controlProgressPercent;
      const hasPp = Boolean(ctrlPower || ppState);
      const ctrlPct = rawCtrlPct !== null && rawCtrlPct !== undefined ? `${Number(rawCtrlPct).toFixed(1)}%` : '—';
      sysEl.textContent = hasPp
        ? formatText(state.flightTranslations.ppSystemStatusLine, sysName, String(role).toUpperCase(), ctrlPower || '—', ppState || '—', ctrlPct)
        : (state.flightTranslations.ppSystemNeutral || '');
    }
    const suggestions = Array.isArray(pp.SuggestedActivities) ? pp.SuggestedActivities : (Array.isArray(pp.suggestedActivities) ? pp.suggestedActivities : []);
    const ppSig = `${langKey}|` + suggestions.map(a => `${a.Priority || a.priority}:${a.Activity || a.activity}:${a.Reason || a.reason}`).join('|');
    renderMemoized('webPowerplaySuggestionsBody', ppSig, () => {
      renderTableRows('webPowerplaySuggestionsBody', suggestions, [
        a => a.Priority || a.priority || '—',
        a => a.Activity || a.activity || '—',
        a => a.Reason || a.reason || '—'
      ], state.flightTranslations.ppSystemNeutral);
    });
  }

  // Encrypted Wingman Sync
  const wing = payload.wingSync;
  const wingCard = document.getElementById('webWingSyncCard');
  const wingMembers = wing ? (Array.isArray(wing.Members) ? wing.Members : (Array.isArray(wing.members) ? wing.members : [])) : [];
  const wingEnabled = Boolean(wing && (wing.Enabled || wing.enabled));
  const showWing = Boolean(wing && (wingEnabled || wingMembers.length > 0));
  if (wingCard) wingCard.hidden = !showWing;
  if (showWing && wing) {
    const wingStatusEl = document.getElementById('webWingCardStatus');
    if (wingStatusEl) {
      const wMode = String(wing.Mode || wing.mode || 'client').toUpperCase();
      const wRoom = wing.RoomId || wing.roomId || '—';
      const wText = wing.StatusText || wing.statusText || '';
      const wPeers = wing.PeerCount ?? wing.peerCount ?? 0;
      wingStatusEl.textContent = formatText(state.flightTranslations.wingCardStatusLine, wMode, wRoom, wText, wPeers);
    }
    const wingSig = `${langKey}|` + wingMembers.map(m => `${m.Commander || m.commander}:${m.DisplayLocation || m.displayLocation}:${m.VitalsDisplay || m.vitalsDisplay}:${m.TargetOrAlertDisplay || m.targetOrAlertDisplay}:${m.ExobioDisplay || m.exobioDisplay}`).join('|');
    renderMemoized('webWingMembersBody', wingSig, () => {
      renderTableRows('webWingMembersBody', wingMembers, [
        m => m.Commander || m.commander || '—',
        m => m.DisplayLocation || m.displayLocation || m.StarSystem || m.starSystem || '—',
        m => m.VitalsDisplay || m.vitalsDisplay || '—',
        m => m.TargetOrAlertDisplay || m.targetOrAlertDisplay || '—',
        m => m.ExobioDisplay || m.exobioDisplay || '—'
      ], '—');
    });
  }

  const routeLyEl = document.getElementById('webCarrierRouteLy');
  if (routeLyEl && !routeLyEl.dataset.tritiumBound) {
    routeLyEl.dataset.tritiumBound = '1';
    routeLyEl.addEventListener('input', () => {
      if (state.lastPayload?.state) renderCarrierTritium(state.lastPayload.state);
    });
  }
  renderCarrierTritium(s);

  const fcMats = s.CarrierMaterials || [];
  document.getElementById('webCarrierMaterialsStatus').textContent = fcMats.length === 0
    ? state.flightTranslations.fcMaterialsWaiting
    : formatText(state.flightTranslations.fcMaterialsCount, s.CarrierMaterialsStation || 'Carrier', fcMats.length);
  const fcMatsSig = `${langKey}|${state.flightTranslations.fcMaterialsWaiting}|` + fcMats.map(m => `${m.DisplayName}:${m.Price}:${m.Stock}:${m.Demand}`).join('|');
  renderMemoized('webCarrierMaterialsTableBody', fcMatsSig, () => {
    renderTableRows('webCarrierMaterialsTableBody', fcMats, [
      m => m.DisplayName, m => `${formatCount(m.Price)} CR`, m => formatCount(m.Stock), m => formatCount(m.Demand)
    ], state.flightTranslations.fcMaterialsWaiting);
  });

  document.getElementById('surfaceLiveCoords').textContent = s.HasLatLong
    ? `${s.BodyName || s.CurrentSystem || '---'} · LAT: ${Number(s.Latitude).toFixed(4)}° · LON: ${Number(s.Longitude).toFixed(4)}° · ALT: ${oneDecimal(s.Altitude)} m · ${state.flightTranslations.heading}: ${Math.round(s.Heading)}°`
    : state.flightTranslations.noSurface;
  updateWebSurfaceGuidance(s);
  const surfEvents = s.RecentSurfaceEvents || [];
  const surfSig = `${langKey}|${state.flightTranslations.noSurface}|` + surfEvents.map(e => `${e.Timestamp}:${e.EventType}:${e.BodyName || ''}:${e.CoordinatesDisplay || ''}`).join('|');
  renderMemoized('surfaceEventsTableBody', surfSig, () => {
    renderTableRows('surfaceEventsTableBody', surfEvents, [
      e => e.Timestamp, e => e.EventType, e => e.BodyName || '—', e => e.Details || '—', e => e.CoordinatesDisplay || '—'
    ], state.flightTranslations.noSurface);
  });

  const matrixKey = `${state.sectionLanguage}:${s.RawFlags}`;
  if (matrixKey !== state.lastStatusMatrixKey) {
    state.lastStatusMatrixKey = matrixKey;
    const flags = [
      { name: state.flightTranslations.gear, on: s.LandingGearDown },
      { name: state.flightTranslations.lights, on: s.LightsOn },
      { name: state.flightTranslations.nightVision, on: s.NightVision },
      { name: state.flightTranslations.scoop, on: s.CargoScoopDeployed },
      { name: state.flightTranslations.hardpoints, on: s.HardpointsDeployed },
      { name: state.flightTranslations.supercruiseStatus, on: s.Supercruise },
      { name: state.flightTranslations.flightAssist, on: s.FlightAssistOff, danger: true },
      { name: state.flightTranslations.analysisMode, on: s.AnalysisMode },
      { name: state.flightTranslations.silentRunning, on: s.SilentRunning, danger: true },
      { name: state.flightTranslations.shieldsOnline, on: s.ShieldsUp },
      { name: state.flightTranslations.massLock, on: s.FsdMassLocked, danger: true },
      { name: state.flightTranslations.docked, on: s.Docked }
    ];

    const matrixEl = document.getElementById('statusMatrix');
    matrixEl.innerHTML = flags.map(f => `
        <div class="flag-btn ${f.on ? 'on' : ''} ${f.danger ? 'danger' : ''}">
          <div style="font-weight:700;font-size:0.84rem;">${escapeHtml(f.name)}</div>
          <div class="state-dot">${escapeHtml(f.on ? '● ' + state.flightTranslations.active : '○ ' + state.flightTranslations.inactive)}</div>
        </div>
      `).join('');
  }

  // Navigation
  document.getElementById('navSys').textContent = s.CurrentSystem || '---';
  document.getElementById('navSec').textContent = s.SecurityLevel || '---';
  document.getElementById('navEco').textContent = s.Economy || '---';
  document.getElementById('navAll').textContent = s.AllegianceIsFallback ? state.flightTranslations.independent : (s.Allegiance || '---');
  document.getElementById('navBody').textContent = s.StationName || s.BodyName || '---';
  const surfaceNumber = (value, digits) => value.toLocaleString(state.sectionLanguage, {
    minimumFractionDigits: digits, maximumFractionDigits: digits, useGrouping: false
  });
  document.getElementById('navCoords').textContent = s.HasLatLong
    ? `LAT: ${surfaceNumber(s.Latitude, 4)}° | LON: ${surfaceNumber(s.Longitude, 4)}° | ALT: ${surfaceNumber(s.Altitude, 1)} m | ${state.flightTranslations.heading}: ${surfaceNumber(s.Heading, 0)}°`
    : state.flightTranslations.noSurface;

  const route = s.NavRoute || [];
  let routeLabel = route.length > 0 ? formatText(state.flightTranslations.remaining, Math.max(0, route.length - 1)) : state.flightTranslations.noRoute;
  if (route.length > 1) {
    if (s.RouteHasNoFuelStar)
      routeLabel += '  ·  ⚠ ' + state.flightTranslations.routeNoFuelStar;
    else if (typeof s.JumpsToNextFuelStar === 'number' && s.JumpsToNextFuelStar > 1)
      routeLabel += '  ·  ' + formatText(state.flightTranslations.routeNextFuelStar, s.JumpsToNextFuelStar);
  }
  document.getElementById('routeCount').textContent = routeLabel;
  const routeSig = `${langKey}|${state.flightTranslations.noRouteFile}|` + route.map(r => `${r.Index}:${r.StarSystem}:${r.StarClass}:${r.IsFuelStar}:${r.StepDistanceLy}:${r.IsCurrentSystem}`).join('|');
  renderMemoized('routeTableBody', routeSig, () => {
    renderTableRows('routeTableBody', route, [
      r => r.Index, r => r.StarSystem, r => r.StarClass, r => r.IsFuelStar ? '✓' : '✕',
      r => `${oneDecimal(r.StepDistanceLy)} ${text.lightYears}`,
      r => `${oneDecimal(r.DistanceFromStartLy)} ${text.lightYears}`
    ], state.flightTranslations.noRouteFile);
    route.forEach((r, index) => {
      const row = document.getElementById('routeTableBody').rows[index];
      row.classList.toggle('current-system', !!r.IsCurrentSystem);
      [0, 2, 3].forEach(column => row.cells[column].classList.add('route-centered'));
      const indicator = document.createElement('span');
      indicator.className = `route-fuel-indicator ${r.IsFuelStar ? 'route-fuel-yes' : 'route-fuel-no'}`;
      indicator.textContent = r.IsFuelStar ? '✓' : '✕';
      row.cells[3].replaceChildren(indicator);
    });
    if (route.length === 0) {
      const emptyCell = document.querySelector('#routeTableBody td');
      if (emptyCell) emptyCell.style.color = 'var(--hud-muted)';
    }
  });
  renderWebRouteStarMap(payload);

  // Cargo hold
  const cargo = s.CargoInventory || [];
  const cargoSig = `${langKey}|${operations.cargoEmpty}|` + cargo.map((c, idx) => `${c.DisplayName}:${c.Count}:${c.Stolen}:${view.cargoStates?.[idx] || ''}`).join('|');
  renderMemoized('cargoTableBody', cargoSig, () => {
    renderTableRows('cargoTableBody', cargo, [
      item => item.DisplayName,
      item => `${formatCount(item.Count)} T`,
      (_, index) => view.cargoStates[index]
    ], operations.cargoEmpty);
    cargo.forEach((item, index) => {
      const row = document.getElementById('cargoTableBody').rows[index];
      if (!row) return;
      row.cells[1].style.fontWeight = '700';
      row.cells[1].style.color = 'var(--hud-accent)';
      if (item.Stolen > 0) row.cells[2].style.color = 'var(--hud-danger)';
    });
  });

  renderMaterials(s);

  const missions = s.ActiveMissions || [];
  document.getElementById('missionsStatus').textContent = missions.length === 0
    ? operations.missionsEmpty
    : formatOperation('missionsWeb', missions.length, payload.missionExpiryWarningHours ?? 24, payload.missionExpiryCriticalHours ?? 1);
  const missionsSig = `${langKey}|${payload.missionExpiryWarningHours ?? 24}|${payload.missionExpiryCriticalHours ?? 1}|${operations.missionsNone}|` +
    missions.map((m, idx) => `${m.MissionId || m.Name}:${view.missions?.[idx]?.remaining || ''}:${m.ObjectiveDisplay || ''}`).join('|');
  renderMemoized('missionsTableBody', missionsSig, () => {
    const missionsBody = document.getElementById('missionsTableBody');
    missionsBody.replaceChildren();
    if (missions.length === 0) {
      const row = document.createElement('tr');
      const cell = document.createElement('td');
      cell.colSpan = 6;
      cell.textContent = operations.missionsNone;
      row.append(cell);
      missionsBody.append(row);
    } else {
      missions.forEach((mission, index) => {
        const row = document.createElement('tr');
        const mv = (view.missions && view.missions[index]) || {};
        const expiry = mission.Expiry ? new Date(mission.Expiry) : null;
        const remainingMs = expiry ? expiry.getTime() - Date.now() : null;
        const values = [
          mv.name || mission.LocalisedName || mission.Name || '',
          mission.DestinationSystem,
          mission.DestinationStation,
          mission.ObjectiveDisplay,
          mv.expiry || '',
          mv.remaining || ''
        ];
        values.forEach(value => {
          const cell = document.createElement('td');
          cell.textContent = value ?? '';
          row.append(cell);
        });
        if (remainingMs !== null && remainingMs <= (payload.missionExpiryCriticalHours ?? 1) * 3600000)
          row.style.color = 'var(--hud-danger)';
        else if (remainingMs !== null && remainingMs <= (payload.missionExpiryWarningHours ?? 24) * 3600000)
          row.style.color = 'var(--hud-secondary)';
        missionsBody.append(row);
      });
    }
  });

  // Journal log
  const events = view.journalEvents;
  const explorationBodies = s.ExplorationBodies || [];
  const exploration = state.explorationTranslations;
  document.getElementById('explorationBodiesStatus').textContent = explorationBodies.length === 0
    ? exploration.empty
    : formatText(exploration.bodyCount, explorationBodies.length, explorationBodies[0].SystemName);
  const portfolioEl = document.getElementById('explorationPortfolio');
  const summaryParts = [];
  if (typeof s.SystemTotalBodies === 'number' && s.SystemTotalBodies > 0) {
    summaryParts.push(s.SystemAllBodiesFound
      ? formatText(exploration.fssProgressComplete, s.SystemTotalBodies)
      : formatText(exploration.fssProgress, s.SystemScannedBodies || 0, s.SystemTotalBodies));
  }
  if ((s.UnsoldCartographyCredits || 0) > 0 || (s.UnsoldExobiologyCredits || 0) > 0) {
    summaryParts.push(exploration.unsoldPortfolio
      .replace('{0:N0}', () => Number(s.UnsoldCartographyCredits || 0).toLocaleString(state.sectionLanguage))
      .replace('{1:N0}', () => Number(s.UnsoldExobiologyCredits || 0).toLocaleString(state.sectionLanguage)));
  }
  portfolioEl.textContent = summaryParts.join('  ·  ');
  portfolioEl.hidden = summaryParts.length === 0;

  const exoCard = document.getElementById('exobiologyTracker');
  const exo = s.ExobiologyTracker;
  if (exo && exo.SamplesCollected > 0 && exo.SamplesCollected < 3) {
    const pct = exo.RequiredDistanceMeters > 0
      ? Math.max(0, Math.min(100, (exo.CurrentDistanceMeters / exo.RequiredDistanceMeters) * 100))
      : 0;
    document.getElementById('exoTrackerTitle').textContent = formatText(
      exploration.exoTrackerTitle, exo.Species || exploration.organicSpeciesFallback, exo.SamplesCollected
    );
    document.getElementById('exoTrackerDist').textContent = (exo.CanSampleNext ? exploration.exoTrackerReady : exploration.exoTrackerDistance)
      .replace('{0:N0}', () => Math.round(exo.CurrentDistanceMeters || 0).toLocaleString(state.sectionLanguage))
      .replace('{1:N0}', () => Number(exo.RequiredDistanceMeters || 500).toLocaleString(state.sectionLanguage));
    document.getElementById('exoTrackerBar').style.width = pct + '%';
    exoCard.hidden = false;
    renderWebExoRadar(exo);
    const guidePanel = document.getElementById('webExoGuidePanel');
    const guideSvg = document.getElementById('webExoGuideSvg');
    const gInfo = payload.exobiologyGuide;
    if (guidePanel && guideSvg && gInfo && gInfo.svgPath) {
      const flT = state.flightTranslations || {};
      guideSvg.replaceChildren();
      const pathEl = document.createElementNS('http://www.w3.org/2000/svg', 'path');
      pathEl.setAttribute('d', gInfo.svgPath);
      pathEl.setAttribute('fill', 'none');
      pathEl.setAttribute('stroke', 'var(--hud-accent)');
      pathEl.setAttribute('stroke-width', '2.4');
      pathEl.setAttribute('stroke-linecap', 'round');
      pathEl.setAttribute('stroke-linejoin', 'round');
      guideSvg.appendChild(pathEl);
      document.getElementById('webExoGuideTerrain').textContent = `${gInfo.genus} · ${flT[gInfo.terrainKey] || gInfo.terrainKey}`;
      document.getElementById('webExoGuideTip').textContent = flT[gInfo.tipKey] || '';
      guidePanel.hidden = false;
    } else if (guidePanel) {
      guidePanel.hidden = true;
    }
  } else {
    exoCard.hidden = true;
  }
  renderWebSystemMap(payload.systemMap);
  renderWebBoxelSurvey(payload.boxelInfo);
  const bodiesSig = `${langKey}|${exploration.emptyTable}|` + explorationBodies.map((b, i) =>
    `${b.BodyName}:${b.HierarchyName || ''}:${b.WasDiscovered}:${b.WasMapped}:${b.AnalysedSpeciesDisplay || ''}:${b.DataSource || ''}:${view.explorationBodies?.[i]?.Estimate || ''}:${b.BiologicalSignalCount || 0}`
  ).join('|');
  renderMemoized('explorationBodiesTableBody', bodiesSig, () => {
    const explorationBodiesBody = document.getElementById('explorationBodiesTableBody');
    explorationBodiesBody.replaceChildren();
    if (explorationBodies.length === 0) {
      const row = document.createElement('tr');
      const cell = document.createElement('td');
      cell.colSpan = 18;
      cell.textContent = exploration.emptyTable;
      row.append(cell);
      explorationBodiesBody.append(row);
    } else {
      explorationBodies.forEach((body, index) => {
        const row = document.createElement('tr');
        const presentation = (view.explorationBodies && view.explorationBodies[index]) || {};
        [
          body.HierarchyName || body.BodyName,
          body.BodyType,
          presentation.Radius,
          presentation.Gravity,
          presentation.Temperature,
          body.AtmosphereDisplay,
          presentation.Materials,
          presentation.Composition,
          presentation.AtmosphereComposition,
          presentation.Orbital,
          body.RingsDisplay,
          presentation.Interest,
          body.GenusesDisplay,
          body.AnalysedSpeciesDisplay
        ].forEach(value => {
          const cell = document.createElement('td');
          cell.textContent = value || '—';
          row.append(cell);
        });
        [
          body.WasDiscovered,
          body.WasMapped
        ].forEach((value, idx) => {
          const cell = document.createElement('td');
          const indicator = document.createElement('span');
          indicator.className = 'exploration-status';
          indicator.textContent = value === true ? '✓' : value === false ? '✗' : '—';
          indicator.style.color = value === true
            ? 'var(--hud-ok)'
            : value === false
              ? 'var(--hud-danger)'
              : 'var(--hud-muted)';
          indicator.title = idx === 0 ? presentation.Discovery : presentation.Mapping;
          cell.append(indicator);
          row.append(cell);
        });
        const estimateCell = document.createElement('td');
        estimateCell.textContent = presentation.Estimate;
        row.append(estimateCell);
        const sourceCell = document.createElement('td');
        sourceCell.textContent = body.DataSource || 'Local';
        if (body.DataSource === 'Spansh') sourceCell.style.color = 'var(--hud-muted)';
        else if (body.DataSource === 'Local+Spansh') sourceCell.style.color = 'var(--hud-ok)';
        row.append(sourceCell);
        explorationBodiesBody.append(row);
      });
    }
  });

  const explorationEvents = new Set([
    'FSSDiscoveryScan',
    'FSSAllBodiesFound',
    'SAAScanComplete',
    'ScanOrganic',
    'CodexEntry',
    'SellExplorationData',
    'MultiSellExplorationData'
  ]);
  const milestones = events.filter(ev => explorationEvents.has(ev.EventType));
  const eventColumns = [ev => ev.Timestamp, ev => ev.EventType, ev => ev.Summary];
  const milestonesSig = `${langKey}|${exploration.milestonesEmpty}|` + milestones.map(e => `${e.Timestamp}:${e.EventType}:${e.Summary}`).join('|');
  renderMemoized('explorationTableBody', milestonesSig, () => {
    renderTableRows('explorationTableBody', milestones, eventColumns, exploration.milestonesEmpty);
    for (const row of document.getElementById('explorationTableBody').rows) {
      if (row.cells.length !== 3) continue;
      row.cells[0].style.fontFamily = 'Consolas,monospace';
      row.cells[0].style.color = 'var(--hud-muted)';
      row.cells[1].style.color = 'var(--hud-accent)';
      row.cells[1].style.fontWeight = '700';
    }
  });
  if (!state.webViewingHistoricalJournal) {
    state.webCurrentJournalEvents = events;
    const journalSig = `${langKey}|${exploration.journalEmpty}|` + events.map(e => `${e.Timestamp}:${e.EventType}:${e.Summary}`).join('|');
    renderMemoized('journalTableBody', journalSig, () => {
      renderTableRows('journalTableBody', events, eventColumns, exploration.journalEmpty);
      for (const row of document.getElementById('journalTableBody').rows) {
        if (row.cells.length !== 3) continue;
        row.cells[0].style.fontFamily = 'Consolas,monospace';
        row.cells[0].style.color = 'var(--hud-muted)';
        row.cells[1].style.color = 'var(--hud-accent)';
        row.cells[1].style.fontWeight = '700';
      }
    });
  }
  if (!state.webJournalFilesLoaded) {
    state.webJournalFilesLoaded = true;
    refreshWebJournalFiles();
  }

  const autoCtxEl = document.getElementById('webAutoContextDeck');
  if (autoCtxEl && typeof payload.autoContextDeck === 'boolean')
    autoCtxEl.checked = payload.autoContextDeck;

  if (payload.autoContextDeck && payload.autoContextDeckTabId) {
    if (payload.autoContextDeckTabId !== state.lastWebAutoContextTabId) {
      state.lastWebAutoContextTabId = payload.autoContextDeckTabId;
      state.activeSectionByTab.set('tab-deck', payload.autoContextDeckTabId);
      state.lastDeckRenderKey = '';
    }
  } else {
    state.lastWebAutoContextTabId = '';
  }

  // Control deck
  if (Array.isArray(payload.deckTabs)) {
    renderCustomDeckTabs(payload.deckTabs);
  }
  renderWebTimedMacros(payload);
  renderWebLogbookAndScreenshots(payload);
  document.body.classList.add('localized');
}

function renderWebTimedMacros(payload) {
  const stopBtn = document.getElementById('btnWebStopMacro');
  if (stopBtn) stopBtn.disabled = !payload.isMacroRunning;

  const actionSel = document.getElementById('webMacroActionSelect');
  if (actionSel && Array.isArray(payload.bindings)) {
    const bSig = `${state.sectionLanguage}|${payload.bindings.length}`;
    if (state.renderSigs.get('webMacroActions') !== bSig) {
      state.renderSigs.set('webMacroActions', bSig);
      const prev = actionSel.value;
      const sorted = [...payload.bindings].sort((a, b) => (a.DisplayName || '').localeCompare(b.DisplayName || ''));
      actionSel.innerHTML = sorted.map(b => `<option value="${escapeHtml(b.ActionId || '')}">${escapeHtml(b.DisplayName || b.ActionId || '')}</option>`).join('');
      if (prev) actionSel.value = prev;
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

function renderWebLogbookAndScreenshots(payload) {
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
    if (preview && document.activeElement !== preview) {
      preview.value = active ? (active.markdown ?? active.Markdown ?? '') : '';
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
    const sig = recent.map(s => `${s.outputFileName || s.OutputFileName}:${s.convertedBytes || s.ConvertedBytes}`).join('|');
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
    filtered.map(({ item, index }) => `${item.Name}:${item.BuyPrice}:${item.SellPrice}:${item.Stock}:${item.ColonisationNeeded}:${payload.operationsView.marketFlags?.[index] || ''}`).join('|');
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

function patchDeckButtonVisuals(button, b) {
  button._deckBtn = b;
  const confirmPending = (state.webDeckConfirmPending.get(b.Id) || 0) > Date.now();
  const safeAccent = isValidCssHexColor(b.AccentHex) ? b.AccentHex.trim() : '';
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
            titleSpan.textContent = state.deckTranslations.confirmTapAgain || '⚠ TAP AGAIN';
            button.style.borderColor = '#EF4444';
            setTimeout(() => {
              if ((state.webDeckConfirmPending.get(curBtn.Id) || 0) <= Date.now()) {
                state.webDeckConfirmPending.delete(curBtn.Id);
                const latest = button._deckBtn || curBtn;
                titleSpan.textContent = latest.Label || latest.ActionId;
                patchDeckButtonVisuals(button, latest);
              }
            }, 2600);
            return;
          }
          state.webDeckConfirmPending.delete(curBtn.Id);
          titleSpan.textContent = curBtn.Label || curBtn.ActionId;
          patchDeckButtonVisuals(button, curBtn);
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


export function renderWebBottomStatusBar(payload) {
  if (typeof refreshWebRowDetailCovasButtonState === 'function') refreshWebRowDetailCovasButtonState();
  if (typeof refreshWebMicButtonsState === 'function') refreshWebMicButtonsState();
  renderWebCovasProposalPopup(payload);
  const leftEl = document.getElementById('webStatusBarLeft');
  if (leftEl && typeof payload.statusBarText === 'string' && payload.statusBarText.trim()) {
    const msg = payload.statusBarText.trim();
    leftEl.textContent = msg;
    leftEl.title = msg;
    leftEl.style.cursor = 'pointer';
    leftEl.onclick = () => {
      const dp = (state.lastPayload && state.lastPayload.detailPopup) || {};
      const statusLabel = dp.statusBar || 'STATUS';
      openWebStandaloneDetail(
        statusLabel,
        statusLabel,
        [{ label: dp.message || 'Message', value: msg }],
        [{ label: `📋 ${statusLabel}`, onClick: () => copyWebQuickText(msg) }]
      );
    };
    if (msg.startsWith('⚠')) {
      leftEl.style.color = 'var(--hud-danger)';
    } else if (msg.startsWith('✓') || msg.startsWith('⬆')) {
      leftEl.style.color = 'var(--hud-ok)';
    } else {
      leftEl.style.color = 'var(--hud-muted)';
    }
  }

  const healthStrip = document.getElementById('webServiceHealthStrip');
  const healthGrid = document.getElementById('webServiceHealthCardsGrid');
  if (healthStrip && Array.isArray(payload.serviceHealth)) {
    const items = payload.serviceHealth;
    const sig = items.map(i => `${i.Id}:${i.Enabled}:${i.Status}:${i.Detail}`).join('|');
    if (sig !== state.lastWebServiceHealthSignature) {
      state.lastWebServiceHealthSignature = sig;
      const enabled = items.filter(i => i.Enabled);
      healthStrip.replaceChildren();
      if (enabled.length === 0) {
        const offPill = document.createElement('span');
        offPill.className = 'service-health-pill status-off';
        offPill.textContent = 'APIs: OFF';
        healthStrip.append(offPill);
      } else {
        enabled.forEach(item => {
          const pill = document.createElement('span');
          pill.className = `service-health-pill ${statusHealthClass(item.Status, true)}`;
          pill.title = `${item.Name}: ${item.Detail}`;
          pill.textContent = item.Name;
          healthStrip.append(pill);
        });
      }

      if (healthGrid) {
        healthGrid.replaceChildren();
        items.forEach(item => {
          const card = document.createElement('div');
          card.className = `service-health-card ${statusHealthClass(item.Status, item.Enabled)}`;
          card.style.cursor = 'pointer';
          card.onclick = () => {
            closeWebServiceHealthOverlay();
            const dp = (state.lastPayload && state.lastPayload.detailPopup) || {};
            const svcFields = [
              { label: dp.state || 'State', value: item.Enabled ? (dp.serviceEnabled || 'Enabled') : (dp.serviceDisabled || 'Disabled') },
              { label: dp.details || 'Details', value: item.Detail || '—' }
            ];
            const svcActions = [];
            if (item.Enabled) {
              svcActions.push({
                label: `🔄 ${dp.syncNow || 'Sync now'}`,
                onClick: () => {
                  closeWebRowDetail();
                  refreshWebServicesHealth();
                }
              });
            }
            openWebStandaloneDetail(dp.externalService || 'EXTERNAL SERVICE', item.Name || '—', svcFields, svcActions);
          };
          const nameEl = document.createElement('div');
          nameEl.className = 'service-health-card-name';
          nameEl.textContent = item.Name || '';
          const detEl = document.createElement('div');
          detEl.className = 'service-health-card-detail';
          detEl.textContent = item.Detail || '';
          card.append(nameEl, detEl);
          healthGrid.append(card);
        });
      }
    }
  }

  const issuesPill = document.getElementById('webStatusBarIssuesPill');
  const issuesList = document.getElementById('webIssuesList');
  if (issuesPill && Array.isArray(payload.diagnosticIssues)) {
    const issues = payload.diagnosticIssues;
    const sig = issues.map(i => `${i.TimestampUtc}:${i.Level}:${i.Category}:${i.Occurrences}:${i.Message}`).join('|');
    if (sig !== state.lastWebIssuesSignature) {
      state.lastWebIssuesSignature = sig;
      if (issues.length === 0) {
        issuesPill.hidden = true;
      } else {
        const totalOccurrences = issues.reduce((acc, i) => acc + Math.max(1, Number(i.Occurrences) || 1), 0);
        const hasError = issues.some(i => String(i.Level || '').toUpperCase() === 'ERROR');
        issuesPill.className = hasError ? 'status-issues-pill' : 'status-issues-pill level-warn';
        issuesPill.textContent = totalOccurrences > issues.length
          ? `🐛 ${issues.length} (${totalOccurrences})`
          : `🐛 ${issues.length}`;
        const first = issues[0];
        issuesPill.title = `${first.Level} [${first.Category}]: ${first.Message}`;
        issuesPill.hidden = false;
      }

      if (issuesList) {
        issuesList.replaceChildren();
        if (issues.length === 0) {
          const emptyEl = document.createElement('div');
          emptyEl.style.color = 'var(--hud-muted)';
          emptyEl.textContent = '✓ 0';
          issuesList.append(emptyEl);
        } else {
          issues.forEach(issue => {
            const isWarn = String(issue.Level || '').toUpperCase() !== 'ERROR';
            const row = document.createElement('div');
            row.className = isWarn ? 'web-issue-row level-warn' : 'web-issue-row';
            row.style.cursor = 'pointer';
            row.onclick = () => {
              closeWebIssuesOverlay();
              const dp = (state.lastPayload && state.lastPayload.detailPopup) || {};
              const issueFields = [
                { label: dp.time || 'Time', value: issue.TimestampUtc || '—' },
                { label: dp.type || 'Type', value: issue.Level || 'WARN' },
                { label: dp.source || 'Source', value: issue.Category || 'General' },
                { label: dp.occurrences || 'Occurrences', value: String(Math.max(1, Number(issue.Occurrences) || 1)) },
                { label: dp.details || 'Details', value: issue.Message || '—' }
              ];
              if (issue.Details) issueFields.push({ label: dp.fullTrace || 'Full trace', value: issue.Details });
              openWebStandaloneDetail(dp.diagnostics || 'DIAGNOSTICS', `${issue.Level || 'WARN'} · ${issue.Category || 'General'}`, issueFields, []);
            };
            const meta = document.createElement('div');
            meta.className = 'web-issue-meta';
            const leftMeta = document.createElement('span');
            const countSuffix = (Number(issue.Occurrences) || 1) > 1 ? ` ×${issue.Occurrences}` : '';
            leftMeta.textContent = `${issue.Level || 'WARN'} [${issue.Category || 'General'}]${countSuffix}`;
            const rightMeta = document.createElement('span');
            rightMeta.textContent = issue.TimestampUtc || '';
            meta.append(leftMeta, rightMeta);
            const msgEl = document.createElement('div');
            msgEl.className = 'web-issue-msg';
            msgEl.textContent = issue.Message || '';
            row.append(meta, msgEl);
            issuesList.append(row);
          });
        }
      }
    }
  }
}

