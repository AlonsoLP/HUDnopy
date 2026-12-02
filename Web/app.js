// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Web/app.js
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Live WebSocket client, MFD rendering, and COVAS AI web UI.
// -----------------------------------------------------------------------------

function formatNumber(n) {
  const num = Number(n);
  if (!Number.isFinite(num)) return '0';
  try {
    return num.toLocaleString(sectionLanguage || undefined);
  } catch {
    return String(num);
  }
}

function formatText(template, ...args) {
  let out = String(template ?? '');
  for (let i = 0; i < args.length; i++) {
    out = out.replaceAll(`{${i}}`, String(args[i] ?? ''));
  }
  return out;
}

let lastPayload = null;
let lastDeckRenderKey = null;
let hasAlertSnapshot = false;
let sectionLanguage = null;
let sectionTranslations = {};
let dashboardTranslations = null;
let coreAlertTranslations = null;
let materialTranslations = null;
let flightTranslations = null;
let operationsTranslations = null;
let deckTranslations = null;
let explorationTranslations = null;
let inputTranslations = null;
let connectionKey = 'connecting';
const activeSectionByTab = new Map();
const seenAlertIds = new Set();
let alertToastTimer = null;
let alertToastId = null;
let activeAlertBannerTopId = null;
let webAlertToastDurationMs = 10000;
let lastSpanshRenderKey = null;
let lastCarrierRenderKey = null;
let lastHeaderModulesKey = null;
let lastStatusMatrixKey = null;
let cachedNumberFormatLang = null;
let cachedNumberFormatter = null;
let selectedGalnetIndex = 0;
let webErrorWindowMinute = 0;
let webErrorReportsInWindow = 0;

function safeStorageGet(key, fallback = null) {
  try {
    return typeof localStorage !== 'undefined' ? localStorage.getItem(key) : fallback;
  } catch {
    return fallback;
  }
}

function safeStorageSet(key, value) {
  try {
    if (typeof localStorage !== 'undefined') localStorage.setItem(key, String(value));
  } catch { }
}

function safeHttpsUrl(raw) {
  if (typeof raw !== 'string') return '';
  const trimmed = raw.trim();
  if (!/^https:\/\//i.test(trimmed)) return '';
  try {
    const parsed = new URL(trimmed);
    return parsed.protocol === 'https:' ? parsed.href : '';
  } catch {
    return '';
  }
}

function safeCsvCell(value) {
  const s = String(value ?? '');
  const guarded = /^[=+\-@\t\r]/.test(s) ? `'${s}` : s;
  return `"${guarded.replace(/"/g, '""')}"`;
}

async function safeReadJson(resp) {
  if (resp.status === 401) {
    location.replace('/login');
    return null;
  }
  try {
    return await resp.json();
  } catch {
    return null;
  }
}

function reportWebClientError(message, source, stack) {
  const nowMin = Math.floor(Date.now() / 60000);
  if (nowMin !== webErrorWindowMinute) {
    webErrorWindowMinute = nowMin;
    webErrorReportsInWindow = 0;
  }
  if (webErrorReportsInWindow >= 5) return;
  webErrorReportsInWindow++;
  try {
    const cleanStack = String(stack || '').replace(/https?:\/\/[^/\s)]+/gi, '').slice(0, 800);
    fetch('/api/client-error', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({
        message: String(message || 'Unknown error').slice(0, 300),
        source: String(source || '').slice(0, 160),
        stack: cleanStack
      })
    }).catch(() => { });
  } catch { }
}

window.addEventListener('error', (event) => {
  let srcPath = '';
  try { srcPath = event?.filename ? new URL(event.filename).pathname : ''; } catch { srcPath = ''; }
  reportWebClientError(
    event?.message || 'Uncaught script error',
    `${srcPath}:${event?.lineno || 0}:${event?.colno || 0}`,
    event?.error?.stack || ''
  );
});

window.addEventListener('unhandledrejection', (event) => {
  const reason = event?.reason;
  reportWebClientError(
    reason?.message || String(reason || 'Unhandled promise rejection'),
    'unhandledrejection',
    reason?.stack || ''
  );
});

function escapeHtml(value) {
  return String(value ?? '')
    .replace(/&/g, '&amp;')
    .replace(/</g, '&lt;')
    .replace(/>/g, '&gt;')
    .replace(/"/g, '&quot;')
    .replace(/'/g, '&#39;');
}
function switchTab(tabId, btn) {
  document.querySelectorAll('.tab-view').forEach(el => el.classList.remove('active'));
  document.querySelectorAll('nav.tabs button').forEach(el => el.classList.remove('active'));
  document.getElementById('tab-' + tabId).classList.add('active');
  btn.classList.add('active');
  const sections = [...document.querySelectorAll(`#tab-${tabId} .module-section`)];
  sections.forEach((section, index) => {
    section.classList.toggle('active', index === 0);
  });
  activeSectionByTab.set(`tab-${tabId}`, sections[0]?.dataset.sectionTitle || null);
  updateSectionTabs();
}

const SECTION_ICONS = {
  'summary': '📊',
  'alerts-activity': '🔔',
  'status-resources': '🚀',
  'ship-systems': '⚡',
  'ship-modules': '🔧',
  'on-foot': '🧑‍🚀',
  'combat': '⚔️',
  'current-system': '🌌',
  'route': '🧭',
  'exploration': '🔭',
  'surface-nav': '🪐',
  'carrier': '🛸',
  'spansh-services': '🛰️',
  'missions': '📜',
  'passengers': '👥',
  'mining': '⛏️',
  'colonisation': '🏗️',
  'cargo': '📦',
  'materials': '💎',
  'engineers': '⚙️',
  'backpack': '🎒',
  'market': '🏪',
  'outfitting': '🔩',
  'shipyard': '🚢',
  'ai-copilot': '🤖',
  'galnet': '📰',
  'cockpit-radio': '📻',
  'exploration-milestones': '🏆',
  'journal': '📖',
  'commander-profile': '🪪'
};

function updateSectionTabs() {
  const activeTab = document.querySelector('.tab-view.active');
  const sectionTabs = document.getElementById('sectionTabs');
  sectionTabs.replaceChildren();
  const sections = activeTab ? [...activeTab.querySelectorAll('.module-section')] : [];
  sectionTabs.classList.toggle('section-tabs-empty', sections.length <= 1);
  if (sections.length <= 1) return;

  const rememberedSection = activeSectionByTab.get(activeTab?.id);
  const selectedSection = sections.find(section => section.dataset.sectionTitle === rememberedSection)
    || sections.find(section => section.classList.contains('active'))
    || sections[0];

  const activeLabel = document.createElement('span');
  activeLabel.className = 'section-active-label';

  sections.forEach((section, index) => {
    const isSelected = section === selectedSection;
    section.classList.toggle('active', isSelected);
    const key = section.dataset.sectionKey;
    if (key && sectionLanguage && !Object.prototype.hasOwnProperty.call(sectionTranslations, key))
      console.error(`Falta la traducción de la sección: ${key}`);
    const label = sectionTranslations[key] || section.dataset.sectionLabel || section.dataset.sectionTitle || `Sección ${index + 1}`;
    if (isSelected) activeLabel.textContent = label;

    const button = document.createElement('button');
    button.type = 'button';
    button.className = 'section-icon-btn';
    button.textContent = (key && SECTION_ICONS[key]) ? SECTION_ICONS[key] : String(index + 1);
    button.title = label;
    button.setAttribute('aria-label', label);
    if ((key && sectionTranslations[key]) || section.dataset.sectionLabel) button.lang = sectionLanguage;
    button.classList.toggle('active', isSelected);
    button.addEventListener('click', () => {
      activeSectionByTab.set(activeTab.id, section.dataset.sectionTitle);
      sections.forEach(item => item.classList.toggle('active', item === section));
      sectionTabs.querySelectorAll('button').forEach(item => item.classList.toggle('active', item === button));
      activeLabel.textContent = label;
    });
    sectionTabs.append(button);
  });
  sectionTabs.append(activeLabel);
}

function showToast(msg) {
  const t = document.getElementById('toast');
  t.textContent = msg;
  t.classList.add('show');
  clearTimeout(window._toastTimer);
  window._toastTimer = setTimeout(() => t.classList.remove('show'), 2400);
}

function renderTableRows(tableBodyId, items, columns, emptyText) {
  const body = document.getElementById(tableBodyId);
  body.replaceChildren();
  if (!items.length) {
    const row = document.createElement('tr');
    const cell = document.createElement('td');
    cell.colSpan = columns.length;
    cell.textContent = emptyText;
    row.append(cell);
    body.append(row);
    return;
  }

  for (const [index, item] of items.entries()) {
    const row = document.createElement('tr');
    for (const column of columns) {
      const cell = document.createElement('td');
      const value = column(item, index);
      cell.textContent = value === null || value === undefined || value === '' ? '—' : String(value);
      row.append(cell);
    }
    body.append(row);
  }
}

function renderSpansh(view) {
  if (!view) {
    console.error('Falta la presentación de Spansh recibida del servidor.');
    return;
  }
  const unifiedStations = Array.isArray(lastPayload && lastPayload.unifiedStations) ? lastPayload.unifiedStations : null;
  const renderKey = JSON.stringify([sectionLanguage, view, unifiedStations]);
  if (renderKey === lastSpanshRenderKey) return;
  lastSpanshRenderKey = renderKey;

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
    header.lang = sectionLanguage;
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

function renderCarrier(view) {
  if (!view) {
    console.error('Falta la presentación del portanaves recibida del servidor.');
    return;
  }
  const renderKey = JSON.stringify([sectionLanguage, view]);
  if (renderKey === lastCarrierRenderKey) return;
  lastCarrierRenderKey = renderKey;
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

const formatCount = value => {
  const lang = sectionLanguage || 'en-GB';
  if (cachedNumberFormatLang !== lang || !cachedNumberFormatter) {
    cachedNumberFormatLang = lang;
    cachedNumberFormatter = new Intl.NumberFormat(lang);
  }
  return cachedNumberFormatter.format(value ?? 0);
};

async function sendCmd(actionId) {
  playWebLocalClickSfx();
  triggerWebHaptic(String(actionId || '').startsWith('Macro:') ? 'confirm' : 'tap');
  try {
    const res = await fetch('/api/command/' + encodeURIComponent(actionId), { method: 'POST' });
    const data = await safeReadJson(res);
    if (!data) {
      if (!res.ok) throw new Error(`HTTP ${res.status}`);
      return;
    }
    if (!res.ok || data.success === false || data.ok === false) triggerWebHaptic('warn');
    showToast(data.message || (inputTranslations ? inputTranslations.commandFallback.replace('{0}', actionId) : 'Command: ' + actionId));
    if (res.ok && data.state && lastPayload && data.sectionLanguage === sectionLanguage) {
      lastPayload.state = data.state;
      lastPayload.onFootStatus = data.onFootStatus;
      lastPayload.operationsView = data.operationsView;
      lastPayload.carrierView = data.carrierView;
      renderState(lastPayload);
    }
  } catch (e) {
    console.error('Command request failed:', e);
    triggerWebHaptic('warn');
    showToast(inputTranslations ? inputTranslations.commandError : 'Error sending command');
  }
}

function buildHeaderMiniGaugeSvg(module) {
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

function renderHeaderModules(modules) {
  const enabledModules = modules.filter(item => item.Enabled);
  const renderKey = JSON.stringify(enabledModules);
  if (renderKey === lastHeaderModulesKey) return;
  lastHeaderModulesKey = renderKey;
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

async function refreshWebGalnet() {
  try { await fetch('/api/galnet/refresh', { method: 'POST' }); } catch { }
}

let galpediaLookupSeq = 0;

async function lookupWebGalpedia() {
  const inp = document.getElementById('webGalpediaInput');
  const station = inp ? inp.value.trim() : '';
  const sumEl = document.getElementById('webGalpediaSummary');
  const fl = (lastPayload && lastPayload.flightTranslations) || {};
  const mySeq = ++galpediaLookupSeq;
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
    if (mySeq !== galpediaLookupSeq) return;
    if (resp.ok && data && data.entry && lastPayload) {
      lastPayload.galpedia = { isLoading: false, entry: data.entry };
      renderWebGalpedia(lastPayload);
    } else if (sumEl) {
      sumEl.textContent = (data && data.message) || (fl.galpediaNotFound || 'No historical biography or lore entry found for {0}.').replace('{0}', station || '...');
    }
  } catch (err) {
    if (mySeq !== galpediaLookupSeq) return;
    if (sumEl) sumEl.textContent = `⚠ ${err?.message || err}`;
  }
}

async function speakWebGalpedia(stop) {
  try {
    await fetch('/api/galpedia/speak', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ stop: !!stop })
    });
  } catch { }
}

function renderWebGalpedia(payload) {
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

async function refreshWebGalaxyStatus() {
  try { await fetch('/api/galaxy-status/refresh', { method: 'POST' }); } catch { }
}

function renderState(payload) {
  lastPayload = payload;
  if (payload.sectionLanguage && payload.sectionLanguage !== sectionLanguage) {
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
      sectionLanguage = payload.sectionLanguage;
      document.documentElement.lang = sectionLanguage;
      sectionTranslations = payload.sectionTranslations;
      dashboardTranslations = payload.dashboardTranslations;
      coreAlertTranslations = payload.coreAlertTranslations;
      materialTranslations = payload.materialTranslations;
      flightTranslations = payload.flightTranslations;
      operationsTranslations = payload.operationsTranslations;
      explorationTranslations = payload.explorationTranslations;
      inputTranslations = payload.inputTranslations;
      document.getElementById('connBadge').textContent = inputTranslations[connectionKey] || document.getElementById('connBadge').textContent;
      document.getElementById('sectionTabs').setAttribute('aria-label', inputTranslations.moduleSections);
      deckTranslations = payload.deckTranslations;
      const deckSearch = document.getElementById('deckSearch');
      deckSearch.placeholder = deckTranslations.search;
      deckSearch.setAttribute('aria-label', deckTranslations.search);
      document.querySelectorAll('[data-operations-key]').forEach(element => {
        const value = operationsTranslations[element.dataset.operationsKey];
        if (typeof value !== 'string' || !value) {
          console.error(`Falta la traducción de operaciones: ${element.dataset.operationsKey}`);
          return;
        }
        element.textContent = value;
        element.lang = sectionLanguage;
      });
      document.querySelectorAll('[data-operations-tooltip-key]').forEach(element => {
        const value = operationsTranslations[element.dataset.operationsTooltipKey];
        if (typeof value !== 'string' || !value) return;
        element.title = value;
        element.setAttribute('aria-label', value);
      });
      if (payload.uiTranslations) {
        document.querySelectorAll('[data-ui-key]').forEach(element => {
          const value = payload.uiTranslations[element.dataset.uiKey];
          if (typeof value === 'string' && value) {
            element.textContent = value;
            element.lang = sectionLanguage;
          }
        });
      }
      document.querySelectorAll('[data-flight-key]').forEach(element => {
        const value = flightTranslations[element.dataset.flightKey];
        if (typeof value !== 'string' || !value) {
          console.error(`Falta la traducción de vuelo: ${element.dataset.flightKey}`);
          return;
        }
        element.textContent = value;
        element.lang = sectionLanguage;
      });
      document.querySelectorAll('[data-flight-tooltip-key]').forEach(element => {
        const value = flightTranslations[element.dataset.flightTooltipKey];
        if (typeof value !== 'string' || !value) return;
        element.title = value;
        element.setAttribute('aria-label', value);
      });
      document.querySelectorAll('[data-flight-placeholder]').forEach(element => {
        const value = flightTranslations[element.dataset.flightPlaceholder];
        if (typeof value === 'string' && value) element.placeholder = value;
      });
      document.querySelectorAll('[data-operations-placeholder]').forEach(element => {
        const value = operationsTranslations[element.dataset.operationsPlaceholder];
        if (typeof value === 'string' && value) element.placeholder = value;
      });
      document.getElementById('materialsTitle').textContent = materialTranslations.title;
      for (const [prefix, searchKey] of [['market', 'marketSearch'], ['profile', 'profileSearch']]) {
        const search = document.getElementById(prefix + 'Search');
        search.placeholder = operationsTranslations[searchKey];
        search.setAttribute('aria-label', operationsTranslations[searchKey]);
        document.getElementById(prefix + 'CategoryFilter').setAttribute('aria-label', materialTranslations.categoryFilter);
      }
      const materialSearch = document.getElementById('materialSearch');
      materialSearch.placeholder = materialTranslations.searchPlaceholder;
      materialSearch.setAttribute('aria-label', materialTranslations.search);
      const categoryFilter = document.getElementById('materialCategoryFilter');
      categoryFilter.setAttribute('aria-label', materialTranslations.categoryFilter);
      ['allCategories', 'raw', 'manufactured', 'encoded'].forEach((key, index) => {
        categoryFilter.options[index].textContent = materialTranslations[key];
      });
      const rarityFilter = document.getElementById('materialRarityFilter');
      rarityFilter.setAttribute('aria-label', materialTranslations.rarityFilter);
      ['allRarities', 'veryCommon', 'common', 'standard', 'rare', 'veryRare', 'unclassified'].forEach((key, index) => {
        rarityFilter.options[index].textContent = index >= 1 && index <= 5
          ? `${materialTranslations[key]} (${index})` : materialTranslations[key];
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
        header.lang = sectionLanguage;
      });
      document.querySelectorAll('[data-deck-key]').forEach(element => {
        const value = deckTranslations?.[element.dataset.deckKey];
        if (typeof value !== 'string' || !value) return;
        element.textContent = value;
        element.lang = sectionLanguage;
      });
      const wishlistTargetEl = document.getElementById('webWishlistTarget');
      if (wishlistTargetEl && materialTranslations?.wishlistTargetTip)
        wishlistTargetEl.title = materialTranslations.wishlistTargetTip;
      const wishlistBtnEl = document.getElementById('btnWebToggleWishlist');
      if (wishlistBtnEl && materialTranslations?.wishlistToggle) {
        wishlistBtnEl.title = materialTranslations.wishlistToggle;
        wishlistBtnEl.setAttribute('aria-label', materialTranslations.wishlistToggle);
      }
      document.querySelectorAll('[data-dashboard-key]').forEach(element => {
        const value = dashboardTranslations[element.dataset.dashboardKey];
        if (typeof value !== 'string' || !value) {
          console.error(`Falta la traducción del panel: ${element.dataset.dashboardKey}`);
          return;
        }
        element.textContent = value;
        element.lang = sectionLanguage;
      });
      document.querySelectorAll('[data-dashboard-tooltip-key]').forEach(element => {
        const value = dashboardTranslations[element.dataset.dashboardTooltipKey];
        if (typeof value !== 'string' || !value) return;
        element.title = value;
        element.setAttribute('aria-label', value);
      });
      const warning = document.getElementById('languageWarning');
      warning.lang = sectionLanguage;
      warning.textContent = payload.languageSettings.partialWarning;
      warning.hidden = !payload.languageSettings.partialWarning;
      document.querySelectorAll('nav.tabs button[data-nav-key]').forEach(button => {
        const text = payload.navigationTranslations[button.dataset.navKey];
        if (!text || !text.label || !text.accessibleName || !text.tooltip) {
          console.error(`Falta la traducción de navegación: ${button.dataset.navKey}`);
          return;
        }
        button.querySelector('.nav-label').textContent = text.label;
        button.lang = sectionLanguage;
        button.title = text.tooltip;
        button.setAttribute('aria-label', text.accessibleName);
      });
      updateSectionTabs();
    }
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
  const operations = operationsTranslations;
  const view = payload.operationsView;
  if (!view) {
    console.error('Falta la presentación de operaciones recibida del servidor.');
    return;
  }
  const formatOperation = (key, ...args) =>
    operations[key].replace(/\{(\d+)\}/g, (_, index) => String(args[Number(index)]));

  if (s.ThemeAccentHex) {
    document.documentElement.style.setProperty('--hud-accent', s.ThemeAccentHex);
    const themeMeta = document.getElementById('pwaThemeColor');
    if (themeMeta) themeMeta.setAttribute('content', s.ThemeAccentHex);
  }
  renderWebCockpitRadio(payload.radioStatus, payload.radioStations, payload.radioPresets, payload.radioOptions, payload.flightTranslations);
  renderWebAudioMixer(payload.audioMixer, payload.radioStatus, payload.radioStations);

  document.getElementById('onFootStatus').textContent = payload.onFootStatus;
  const telemetry = (value, fractionDigits, multiplier, unit) => value == null
    ? '---' : (value * multiplier).toLocaleString(sectionLanguage, { maximumFractionDigits: fractionDigits, useGrouping: false }) + unit;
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
  renderTableRows('passengerTableBody', passengers, [
    (_, index) => view.passengerTypes[index],
    item => item.Count == null ? '—' : formatCount(item.Count),
    item => item.DestinationSystem,
    item => item.DestinationStation,
    (_, index) => view.passengerExpiries[index],
    item => item.MissionId
  ], operations.passengersEmpty);

  const backpack = s.BackpackInventory || [];
  document.getElementById('backpackStatus').textContent = backpack.length
    ? formatOperation('backpackCount', backpack.length)
    : operations.backpackWaiting;
  window.__lastUnifiedOnFoot = Array.isArray(payload.unifiedOnFoot) ? payload.unifiedOnFoot : [];

  renderMarket(payload);

  document.getElementById('outfittingStatus').textContent = view.outfittingStatus;
  renderTableRows('outfittingTableBody', s.Outfitting?.Items || [], [
    item => item.Id,
    item => item.DisplayName,
    item => `${formatCount(item.BuyPrice)} CR`
  ], operations.outfittingEmpty);

  document.getElementById('shipyardStatus').textContent = view.shipyardStatus;
  renderTableRows('shipyardTableBody', s.Shipyard?.Items || [], [
    item => item.DisplayName,
    item => `${formatCount(item.ShipPrice)} CR`
  ], operations.shipyardEmpty);

  renderProfile(payload);

  const colonisation = s.Colonisation || {};
  document.getElementById('colonisationStatus').textContent = view.constructionStatus;
  document.getElementById('colonisationProgress').textContent = view.constructionProgress;
  renderTableRows('colonisationTableBody', colonisation.Resources || [], [
    item => item.DisplayName,
    item => formatCount(item.RequiredAmount),
    item => formatCount(item.ProvidedAmount),
    item => `${formatCount(item.Payment)} CR`
  ], operations.resourcesEmpty);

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
  let tickFull = (flightTranslations && flightTranslations.bgsTickUnavailable) || '---';
  if (gs.LastBgsTickUtc) {
    const tickDate = new Date(gs.LastBgsTickUtc);
    if (!isNaN(tickDate.getTime())) {
      const diffMin = Math.max(0, Math.floor((Date.now() - tickDate.getTime()) / 60000));
      const elapsed = diffMin >= 60 ? `${Math.floor(diffMin / 60)}h ${String(diffMin % 60).padStart(2, '0')}m` : `${diffMin}m`;
      const utcStr = tickDate.toISOString().slice(0, 16).replace('T', ' ');
      const localStr = tickDate.toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' });
      tickShort = `${localStr} (${elapsed})`;
      tickFull = (flightTranslations && flightTranslations.bgsTickInfo)
        ? flightTranslations.bgsTickInfo.replace('{0}', utcStr).replace('{1}', localStr).replace('{2}', elapsed)
        : `${utcStr} UTC (${localStr} · ${elapsed})`;
    }
  }
  if (gsLine) {
    gsLine.textContent = (flightTranslations && flightTranslations.galaxyServerStatus)
      ? flightTranslations.galaxyServerStatus.replace('{0}', serverMsg).replace('{1}', tickShort)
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
      fcRunway.textContent = (flightTranslations && flightTranslations.carrierUpkeepRunway)
        ? flightTranslations.carrierUpkeepRunway.replace('{0}', formatCount(wksBase)).replace('{1}', formatCount(wksTyp)).replace('{2}', mosTyp)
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
      renderTableRows('webCarrierCargoTableBody', unifiedCarrier, [
        item => item.Commodity,
        item => item.StockDisplay || '—',
        item => item.MarketSummary || '—',
        item => item.OrderType || '—',
        item => item.OrderQuantityDisplay || '—',
        item => item.OriginSystem || '—',
        item => item.DataSource || 'Cargo'
      ], '');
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
    if (inaraLink) {
      const safeInara = safeHttpsUrl(inaraUrl);
      inaraLink.href = safeInara || '#';
      inaraLink.hidden = !safeInara;
    }
    edsmCard.hidden = !edsmBadge.textContent && !inaraUrl;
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
          ? operations.cargoMarketSummary.replace('{0}', formatCount(totalSell)).replace('{1}', formatCount(totalProfit)).replace('{2}', '')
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
          ? operations.cargoColonisationMatches.replace('{0}', matches.join(', '))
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
        ? operations.missionsBySystem.replace('{0}', parts.join('  |  '))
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
        ? operations.missionsMissingCargo.replace('{0}', missing.slice(0, 4).join(', '))
        : `⚠ ${missing.slice(0, 4).join(', ')}`;
      mWarnEl.hidden = false;
    } else {
      mWarnEl.hidden = true;
    }
  }

  // Engineering Wishlist (live + interactive blueprint planner)
  const wishRows = Array.isArray(payload.engineeringWishlist) ? payload.engineeringWishlist : [];
  const bpSel = document.getElementById('webEngineeringBlueprint');
  if (bpSel && Array.isArray(payload.engineeringCatalog) && bpSel.options.length === 0) {
    bpSel.innerHTML = payload.engineeringCatalog.map(b => `<option value="${escapeHtml(b.Id || b.id || '')}">${escapeHtml(b.DisplayName || b.displayName || '')}</option>`).join('');
  }
  renderTableRows('webWishlistTableBody', wishRows, [
    r => r.MaterialName,
    r => r.Category,
    r => formatCount(r.Required),
    r => formatCount(r.Owned),
    r => r.StatusDisplay
  ], '');

  // Mining filter sync
  const mTargetsEl = document.getElementById('webMiningTargets');
  if (mTargetsEl && document.activeElement !== mTargetsEl && typeof payload.miningTargets === 'string') {
    mTargetsEl.value = payload.miningTargets;
  }
  const mPctEl = document.getElementById('webMiningMinPercent');
  if (mPctEl && document.activeElement !== mPctEl && typeof payload.miningMinPercent === 'number') {
    mPctEl.value = String(payload.miningMinPercent);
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
      mktColEl.textContent = formatText(operationsTranslations.marketColonisationMatch || '★ Colonisation supplies in stock ({0}): {1}', colMatches.length, colMatches.map(m => `${m.DisplayName}: ${formatCount(m.ColonisationNeeded || m.Stock)} t`).join(' · '));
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
      renderTableRows('webStoredShipsTableBody', ships, [
        x => x.ShipType,
        x => x.ShipName || '---',
        x => x.StarSystem || '---',
        x => x.StationName || '---',
        x => x.ValueDisplay || `${formatCount(x.Value)} CR`
      ], '');
    }
  }
  const storedModsSec = document.getElementById('webStoredModulesSection');
  const storedMods = Array.isArray(s.StoredModules) ? s.StoredModules : [];
  if (storedModsSec) {
    storedModsSec.hidden = storedMods.length === 0;
    if (storedMods.length > 0) {
      renderTableRows('webStoredModulesTableBody', storedMods, [
        m => m.DisplayName || m.Name,
        m => m.Engineering || '—',
        m => m.StarSystem || '---',
        m => m.StationName || '---',
        m => m.PriceDisplay || '—'
      ], '');
    }
  }
  const cgSec = document.getElementById('webCommunityGoalsSection');
  if (cgSec) {
    cgSec.hidden = cgs.length === 0;
    if (cgs.length > 0) {
      renderTableRows('webCommunityGoalsTableBody', cgs, [
        g => g.Title,
        g => g.StarSystem || '---',
        g => g.StationName || '---',
        g => g.ProgressDisplay || formatCount(g.CurrentTotal),
        g => g.ExpiryDisplay || '---'
      ], '');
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
  if (articles.length === 0 || selectedGalnetIndex >= articles.length) {
    selectedGalnetIndex = 0;
  }
  if (galnetTbody) {
    galnetTbody.innerHTML = '';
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
        tr.classList.toggle('current-system', idx === selectedGalnetIndex);
        tr.onclick = () => {
          selectedGalnetIndex = idx;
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
        if (idx === selectedGalnetIndex && galnetBodyEl) {
          galnetBodyEl.textContent = `${art.Title}\n(${art.Date})\n\n${art.Body || ''}`;
        }
      });
    }
  }

  function renderAlerts(payload) {
    const alerts = payload.alerts || [];
    const activeAlerts = payload.activeAlerts || [];
    const bannerAlertIds = new Set(payload.bannerAlertIds || []);
    const toastSec = Number(payload.alertToastDurationSeconds);
    webAlertToastDurationMs = (Number.isFinite(toastSec) ? Math.min(15, Math.max(3, toastSec)) : 10) * 1000;

    const activeBanner = document.getElementById('activeAlertBanner');
    if (activeAlerts.length > 0) {
      const current = activeAlerts[0];
      activeAlertBannerTopId = current.Id || null;
      const severityName = ['information', 'warning', 'critical'][current.Severity] || 'information';
      activeBanner.className = `alert-${severityName}`;
      const args = activeAlerts.length === 1 ? [current.Title] : [activeAlerts.length, current.Title];
      const template = activeAlerts.length === 1 ? coreAlertTranslations.activeOne : coreAlertTranslations.activeMany;
      document.getElementById('activeAlertBannerTitle').textContent = template.replace(/\{(\d+)\}/g, (_, index) => args[Number(index)]);
      document.getElementById('activeAlertBannerMessage').textContent = current.Message || '';
      activeBanner.hidden = false;
    } else {
      activeAlertBannerTopId = null;
      activeBanner.hidden = true;
    }

    const list = document.getElementById('alertList');
    list.replaceChildren();
    const currentToast = alerts.find(alert => alert.Id === alertToastId);
    if (currentToast && document.getElementById('alertToast').classList.contains('show')) {
      document.getElementById('alertToastTitle').textContent = currentToast.Title || inputTranslations.alertFallback;
      document.getElementById('alertToastMessage').textContent = currentToast.Message;
    }
    if (alerts.length === 0) {
      list.textContent = dashboardTranslations.noAlerts;
      hasAlertSnapshot = true;
      return;
    }

    alerts.slice(0, 8).forEach(alert => {
      const item = document.createElement('div');
      const severity = ['information', 'warning', 'critical'][alert.Severity] || 'information';
      item.className = `alert-item alert-${severity}`;
      const heading = document.createElement('div');
      heading.className = 'alert-item-title';
      heading.textContent = alert.Title || inputTranslations.alertFallback;
      const time = document.createElement('span');
      time.className = 'alert-time';
      time.textContent = new Date(alert.Timestamp).toLocaleTimeString(sectionLanguage);
      heading.append(time);
      const message = document.createElement('div');
      message.className = 'alert-item-message';
      message.textContent = alert.Message || '';
      item.append(heading, message);
      list.append(item);

      if (!seenAlertIds.has(alert.Id)) {
        seenAlertIds.add(alert.Id);
        if (hasAlertSnapshot && alerts[0].Id === alert.Id && !bannerAlertIds.has(alert.AlertId))
          showAlertToast(alert);
      }
    });
    hasAlertSnapshot = true;
  }

  function showAlertToast(alert) {
    alertToastId = alert.Id;
    document.getElementById('alertToastTitle').textContent = alert.Title || inputTranslations.alertFallback;
    document.getElementById('alertToastMessage').textContent = alert.Message || '';
    const toast = document.getElementById('alertToast');
    const severity = ['information', 'warning', 'critical'][alert.Severity] || 'information';
    toast.className = `alert-${severity}`;
    toast.classList.add('show');
    clearTimeout(alertToastTimer);
    alertToastTimer = setTimeout(() => { toast.classList.remove('show'); alertToastId = null; }, webAlertToastDurationMs);
  }

  window.dismissActiveAlertBanner = function dismissActiveAlertBanner() {
    if (!activeAlertBannerTopId) return;
    const id = activeAlertBannerTopId;
    fetch('/api/alerts/dismiss', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ id })
    }).catch(() => {});
  };

  if (s.ThemeSecondaryHex) {
    document.documentElement.style.setProperty('--hud-secondary', s.ThemeSecondaryHex);
  }

  function applyNavigationMenuPosition(position) {
    const workspace = document.getElementById('workspace');
    const allowedPositions = ['left', 'right', 'top', 'bottom'];
    const safePosition = allowedPositions.includes(position) ? position : 'left';
    workspace.classList.remove(...allowedPositions.map(value => `layout-${value}`));
    workspace.classList.add(`layout-${safePosition}`);
  }

  const hasSessionData = s.CommanderName && s.CommanderName !== 'CMDR DESCONOCIDO';
  const text = dashboardTranslations;
  const shipName = !hasSessionData && s.ShipName === 'SIN SEÑAL' ? text.noSignal : (s.ShipName || '---');
  const oneDecimal = value => Number(value).toLocaleString(sectionLanguage, { minimumFractionDigits: 1, maximumFractionDigits: 1 });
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
      ? flightTranslations.copilotJumpHazard
      : s.JumpTargetIsScoopable
        ? flightTranslations.copilotJumpScoopable
        : flightTranslations.copilotJumpNonScoopable;
    copilotItems.push(flightTranslations.copilotJumpTarget
      .replace('{0}', s.JumpTargetSystem)
      .replace('{1}', s.JumpTargetStarClass || '')
      .replace('{2}', starNote));
  }
  if (typeof s.ApproachBodyGravityG === 'number' && s.ApproachBodyGravityG >= 1.5) {
    copilotItems.push(flightTranslations.copilotHighGravity.replace('{0}', oneDecimal(s.ApproachBodyGravityG)));
  }
  if (s.HasLimpetController) {
    copilotItems.push(s.LimpetCount === 0
      ? flightTranslations.copilotNoLimpets
      : flightTranslations.copilotLimpets.replace('{0}', s.LimpetCount));
  }
  if (typeof s.FsdHealthPercent === 'number') {
    if (s.FsdHealthPercent < 80)
      copilotItems.push(flightTranslations.copilotFsdWear.replace('{0}', Math.round(s.FsdHealthPercent)));
    else if (s.IsFsdSupercharged)
      copilotItems.push(flightTranslations.copilotFsdSupercharged.replace('{0}', Math.round(s.FsdHealthPercent)));
  }
  if (s.SupercruiseOverdriveActive) copilotItems.push(flightTranslations.copilotScoActive);
  if (!s.Docked && !s.Landed && !s.Supercruise && s.HasStatusTelemetry) {
    const blockers = [];
    if (s.LandingGearDown) blockers.push(flightTranslations.gear);
    if (s.CargoScoopDeployed) blockers.push(flightTranslations.scoop);
    if (s.HardpointsDeployed) blockers.push(flightTranslations.hardpoints);
    if (blockers.length > 0) copilotItems.push(flightTranslations.copilotBlockers.replace('{0}', blockers.join(', ')));
  }
  document.getElementById('copilotTacticalStatus').textContent = copilotItems.length > 0
    ? copilotItems.join('  ·  ')
    : flightTranslations.copilotNominal;

  const targetBox = document.getElementById('webTargetCard');
  const target = s.CurrentTarget;
  if (target && target.Ship) {
    const rankPart = target.PilotRank ? ` [${target.PilotRank}]` : '';
    const pilotPart = target.PilotName ? ` · ${target.PilotName}${rankPart}` : '';
    document.getElementById('webTargetHeader').textContent = `${target.Ship}${pilotPart}`;
    const legal = target.IsWanted ? flightTranslations.targetWanted : (target.LegalStatus || flightTranslations.targetClean);
    const bountyPart = target.Bounty > 0 ? ` · ${flightTranslations.targetBounty.replace('{0}', formatCount(target.Bounty))}` : '';
    const factionPart = target.Faction ? ` · ${target.Faction}` : '';
    const stEl = document.getElementById('webTargetStatus');
    stEl.textContent = `${legal}${bountyPart}${factionPart}`;
    stEl.style.color = target.IsWanted ? 'var(--hud-danger)' : 'var(--hud-text)';
    const shTxt = target.ShieldHealth != null ? `${oneDecimal(target.ShieldHealth)}%` : '—';
    const huTxt = target.HullHealth != null ? `${oneDecimal(target.HullHealth)}%` : '—';
    let vitals = flightTranslations.targetShieldHull.replace('{0}', shTxt).replace('{1}', huTxt);
    if (target.Subsystem) {
      const subH = target.SubsystemHealth != null ? `${oneDecimal(target.SubsystemHealth)}%` : '—';
      vitals += ` · ${flightTranslations.targetSubsystem.replace('{0}', target.Subsystem).replace('{1}', subH)}`;
    }
    document.getElementById('webTargetVitals').textContent = vitals;
    targetBox.hidden = false;
  } else {
    targetBox.hidden = true;
  }

  const vehicleBox = document.getElementById('vehicleTelemetryBox');
  if (s.InSRV || s.InFighter) {
    const vParts = [];
    if (s.InSRV) {
      vParts.push(flightTranslations.vehicleSrv);
      vParts.push(`${flightTranslations.srvHandbrake}: ${s.SrvHandbrake ? flightTranslations.active : flightTranslations.inactive}`);
      vParts.push(`${flightTranslations.srvDriveAssist}: ${s.SrvDriveAssist ? flightTranslations.active : flightTranslations.inactive}`);
      vParts.push(`${flightTranslations.srvTurret}: ${s.SrvUsingTurretView ? flightTranslations.active : (s.SrvTurretRetracted ? flightTranslations.srvRetracted : flightTranslations.inactive)}`);
      if (s.SrvHighBeam) vParts.push(flightTranslations.srvHighBeam);
    }
    if (s.InFighter) vParts.push(flightTranslations.vehicleFighter);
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
    ? flightTranslations.modulesWaiting
    : (byPrio.length > 0
      ? flightTranslations.modulesPowerSummary.replace('{0}', totalPower.toFixed(2)).replace('{1}', byPrio.join(' · '))
      : flightTranslations.modulesCount.replace('{0}', shipModules.length));
  const ammoList = shipModules.filter(m => m.AmmoInClip != null || m.AmmoInHopper != null).slice(0, 8).map(m => `${m.DisplayName}: ${m.AmmoDisplay}`);
  document.getElementById('modulesAmmoSummary').textContent = ammoList.length > 0
    ? flightTranslations.modulesAmmoSummary.replace('{0}', ammoList.join(' · '))
    : '';
  renderTableRows('shipModulesTableBody', shipModules, [
    m => m.Slot, m => m.DisplayName, m => m.HealthDisplay, m => m.PriorityDisplay, m => m.PowerDisplay, m => m.AmmoDisplay, m => m.Engineering || '—'
  ], flightTranslations.modulesWaiting);

  const shipLocker = s.ShipLockerInventory || [];
  document.getElementById('shipLockerStatus').textContent = shipLocker.length === 0
    ? operations.shipLockerWaiting
    : formatOperation('shipLockerCount', shipLocker.length);
  renderWebShipLockerFilter();

  const engineers = s.Engineers || [];
  document.getElementById('engineersStatus').textContent = engineers.length === 0
    ? operations.engineersWaiting
    : formatOperation('engineersCount', engineers.length);
  renderTableRows('engineersTableBody', engineers, [
    e => e.Name, e => e.Progress || '—', e => e.RankDisplay || '—'
  ], operations.engineersWaiting);

  const asteroid = s.LastProspectedAsteroid;
  document.getElementById('webProspectorSummary').textContent = asteroid
    ? `${asteroid.Timestamp} · ${asteroid.SummaryDisplay} (${oneDecimal(asteroid.Remaining)}%)`
    : operations.prospectorWaiting;
  const mining = s.MiningSession || {};
  const nonLimpet = Math.max(0, (s.CargoUsed || 0) - (s.LimpetCount || 0));
  const fillPct = s.CargoCapacity > 0 ? Math.min(100, Math.round(nonLimpet * 100 / s.CargoCapacity)) : 0;
  document.getElementById('webMiningSessionStats').textContent = operations.miningSessionSummary
    .replace('{0}', mining.TotalRefinedTons || 0)
    .replace('{1}', oneDecimal(mining.TonsPerHour || 0))
    .replace('{2}', mining.AsteroidsProspected || 0)
    .replace('{3}', fillPct);
  renderTableRows('miningRefinedTableBody', mining.RefinedByMineral || [], [
    m => m.Mineral, m => formatCount(m.Tons)
  ], operations.prospectorWaiting);

  const combat = s.CombatSession || {};
  document.getElementById('webCombatSessionStats').textContent = operations.combatSessionSummary
    .replace('{0}', formatCount(combat.TotalKills || 0))
    .replace('{1}', formatCount(combat.PendingCredits || 0))
    .replace('{2}', formatCount(combat.CreditsPerHour || 0));
  renderTableRows('combatFactionsTableBody', combat.ByFaction || [], [
    f => f.Faction, f => formatCount(f.Kills), f => `${formatCount(f.PendingCredits)} CR`
  ], operations.massacreEmpty);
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
    document.getElementById('webMassacreSummary').textContent = operations.massacreSummary
      .replace('{0}', formatCount(totalM))
      .replace('{1}', formatCount(effKills))
      .replace('{2}', formatCount(totalR));
  }
  renderTableRows('massacreStacksTableBody', stacks, [
    m => m.IssuingFaction, m => m.TargetFaction, m => formatCount(m.MissionCount), m => formatCount(m.RequiredKills), m => `${formatCount(m.TotalReward)} CR`
  ], operations.massacreEmpty);

  const sess = s.SessionStats || {};
  const netSign = (sess.NetCredits || 0) >= 0 ? '+' : '';
  const dashT = payload.dashboardTranslations || {};
  if (dashT.sessionStatsSummary) {
    document.getElementById('webSessionStatsSummary').textContent = dashT.sessionStatsSummary
      .replace('{0}', `${netSign}${formatCount(sess.NetCredits || 0)}`)
      .replace('{1}', formatCount(sess.CreditsPerHour || 0))
      .replace('{2}', formatCount(sess.SystemsVisited || 0))
      .replace('{3}', oneDecimal(sess.TotalDistanceLy || 0))
      .replace('{4}', formatCount(sess.BodiesScanned || 0))
      .replace('{5}', formatCount(sess.OrganicsAnalysed || 0))
      .replace('{6}', formatCount(sess.MissionsCompleted || 0));
  }

  const noteCard = document.getElementById('webSystemNoteCard');
  if (noteCard) {
    noteCard.hidden = false;
  }

  document.getElementById('webPowerplaySummary').textContent = s.PowerplaySummary
    ? flightTranslations.bgsPowerplay.replace('{0}', s.PowerplaySummary)
    : flightTranslations.bgsNoPowerplay;
  const unifiedFactions = Array.isArray(payload.unifiedFactions) ? payload.unifiedFactions : (s.SystemFactions || []);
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
  ], flightTranslations.bgsNoPowerplay);

  const routeLyEl = document.getElementById('webCarrierRouteLy');
  if (routeLyEl && !routeLyEl.dataset.tritiumBound) {
    routeLyEl.dataset.tritiumBound = '1';
    routeLyEl.addEventListener('input', () => { if (lastPayload) renderState(lastPayload); });
  }
  const routeLy = parseFloat(routeLyEl?.value);
  const tritEl = document.getElementById('webCarrierTritiumResult');
  if (Number.isFinite(routeLy) && routeLy > 0) {
    const clampedRouteLy = Math.min(routeLy, 100000);
    const cap = s.Carrier?.Capacity || 0, free = s.Carrier?.FreeSpace || 0;
    const usedCapacity = cap > 0 ? Math.max(0, cap - free) : (s.Carrier?.Cargo || 0);
    const fuel = Math.max(0, s.Carrier?.Fuel || 0);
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
    tritEl.textContent = flightTranslations.tritiumResult
      .replace('{0}', jumps)
      .replace('{1}', formatCount(totalT))
      .replace('{2}', formatCount(fuel))
      .replace('{3}', depotJumps)
      .replace('{4}', formatCount(initialExtraMass));
  } else {
    tritEl.textContent = flightTranslations.tritiumPrompt;
  }

  const fcMats = s.CarrierMaterials || [];
  document.getElementById('webCarrierMaterialsStatus').textContent = fcMats.length === 0
    ? flightTranslations.fcMaterialsWaiting
    : flightTranslations.fcMaterialsCount.replace('{0}', s.CarrierMaterialsStation || 'Carrier').replace('{1}', fcMats.length);
  renderTableRows('webCarrierMaterialsTableBody', fcMats, [
    m => m.DisplayName, m => `${formatCount(m.Price)} CR`, m => formatCount(m.Stock), m => formatCount(m.Demand)
  ], flightTranslations.fcMaterialsWaiting);

  document.getElementById('surfaceLiveCoords').textContent = s.HasLatLong
    ? `${s.BodyName || s.CurrentSystem || '---'} · LAT: ${Number(s.Latitude).toFixed(4)}° · LON: ${Number(s.Longitude).toFixed(4)}° · ALT: ${oneDecimal(s.Altitude)} m · ${flightTranslations.heading}: ${Math.round(s.Heading)}°`
    : flightTranslations.noSurface;
  updateWebSurfaceGuidance(s);
  renderTableRows('surfaceEventsTableBody', s.RecentSurfaceEvents || [], [
    e => e.Timestamp, e => e.EventType, e => e.BodyName || '—', e => e.Details || '—', e => e.CoordinatesDisplay || '—'
  ], flightTranslations.noSurface);

  const matrixKey = `${sectionLanguage}:${s.RawFlags}`;
  if (matrixKey !== lastStatusMatrixKey) {
    lastStatusMatrixKey = matrixKey;
    const flags = [
      { name: flightTranslations.gear, on: s.LandingGearDown },
      { name: flightTranslations.lights, on: s.LightsOn },
      { name: flightTranslations.nightVision, on: s.NightVision },
      { name: flightTranslations.scoop, on: s.CargoScoopDeployed },
      { name: flightTranslations.hardpoints, on: s.HardpointsDeployed },
      { name: flightTranslations.supercruiseStatus, on: s.Supercruise },
      { name: flightTranslations.flightAssist, on: s.FlightAssistOff, danger: true },
      { name: flightTranslations.analysisMode, on: s.AnalysisMode },
      { name: flightTranslations.silentRunning, on: s.SilentRunning, danger: true },
      { name: flightTranslations.shieldsOnline, on: s.ShieldsUp },
      { name: flightTranslations.massLock, on: s.FsdMassLocked, danger: true },
      { name: flightTranslations.docked, on: s.Docked }
    ];

    const matrixEl = document.getElementById('statusMatrix');
    matrixEl.innerHTML = flags.map(f => `
        <div class="flag-btn ${f.on ? 'on' : ''} ${f.danger ? 'danger' : ''}">
          <div style="font-weight:700;font-size:0.84rem;">${escapeHtml(f.name)}</div>
          <div class="state-dot">${escapeHtml(f.on ? '● ' + flightTranslations.active : '○ ' + flightTranslations.inactive)}</div>
        </div>
      `).join('');
  }

  // Navegación
  document.getElementById('navSys').textContent = s.CurrentSystem || '---';
  document.getElementById('navSec').textContent = s.SecurityLevel || '---';
  document.getElementById('navEco').textContent = s.Economy || '---';
  document.getElementById('navAll').textContent = s.AllegianceIsFallback ? flightTranslations.independent : (s.Allegiance || '---');
  document.getElementById('navBody').textContent = s.StationName || s.BodyName || '---';
  const surfaceNumber = (value, digits) => value.toLocaleString(sectionLanguage, {
    minimumFractionDigits: digits, maximumFractionDigits: digits, useGrouping: false
  });
  document.getElementById('navCoords').textContent = s.HasLatLong
    ? `LAT: ${surfaceNumber(s.Latitude, 4)}° | LON: ${surfaceNumber(s.Longitude, 4)}° | ALT: ${surfaceNumber(s.Altitude, 1)} m | ${flightTranslations.heading}: ${surfaceNumber(s.Heading, 0)}°`
    : flightTranslations.noSurface;

  const route = s.NavRoute || [];
  let routeLabel = route.length > 0 ? flightTranslations.remaining.replace('{0}', Math.max(0, route.length - 1)) : flightTranslations.noRoute;
  if (route.length > 1) {
    if (s.RouteHasNoFuelStar)
      routeLabel += '  ·  ⚠ ' + flightTranslations.routeNoFuelStar;
    else if (typeof s.JumpsToNextFuelStar === 'number' && s.JumpsToNextFuelStar > 1)
      routeLabel += '  ·  ' + flightTranslations.routeNextFuelStar.replace('{0}', s.JumpsToNextFuelStar);
  }
  document.getElementById('routeCount').textContent = routeLabel;
  renderTableRows('routeTableBody', route, [
    r => r.Index, r => r.StarSystem, r => r.StarClass, r => r.IsFuelStar ? '✓' : '✕',
    r => `${oneDecimal(r.StepDistanceLy)} ${text.lightYears}`,
    r => `${oneDecimal(r.DistanceFromStartLy)} ${text.lightYears}`
  ], flightTranslations.noRouteFile);
  route.forEach((r, index) => {
    const row = document.getElementById('routeTableBody').rows[index];
    row.classList.toggle('current-system', !!r.IsCurrentSystem);
    [0, 2, 3].forEach(column => row.cells[column].classList.add('route-centered'));
    const indicator = document.createElement('span');
    indicator.className = `route-fuel-indicator ${r.IsFuelStar ? 'route-fuel-yes' : 'route-fuel-no'}`;
    indicator.textContent = r.IsFuelStar ? '✓' : '✕';
    row.cells[3].replaceChildren(indicator);
  });
  if (route.length === 0)
    document.querySelector('#routeTableBody td').style.color = 'var(--hud-muted)';

  // Bodega
  const cargo = s.CargoInventory || [];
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

  renderMaterials(s);

  const missionsBody = document.getElementById('missionsTableBody');
  missionsBody.replaceChildren();
  const missions = s.ActiveMissions || [];
  document.getElementById('missionsStatus').textContent = missions.length === 0
    ? operations.missionsEmpty
    : formatOperation('missionsWeb', missions.length, payload.missionExpiryWarningHours ?? 24, payload.missionExpiryCriticalHours ?? 1);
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

  // Diario
  const events = view.journalEvents;
  const explorationBodies = s.ExplorationBodies || [];
  const exploration = explorationTranslations;
  document.getElementById('explorationBodiesStatus').textContent = explorationBodies.length === 0
    ? exploration.empty
    : exploration.bodyCount.replace('{0}', explorationBodies.length).replace('{1}', explorationBodies[0].SystemName);
  const portfolioEl = document.getElementById('explorationPortfolio');
  const summaryParts = [];
  if (typeof s.SystemTotalBodies === 'number' && s.SystemTotalBodies > 0) {
    summaryParts.push(s.SystemAllBodiesFound
      ? exploration.fssProgressComplete.replace('{0}', s.SystemTotalBodies)
      : exploration.fssProgress.replace('{0}', s.SystemScannedBodies || 0).replace('{1}', s.SystemTotalBodies));
  }
  if ((s.UnsoldCartographyCredits || 0) > 0 || (s.UnsoldExobiologyCredits || 0) > 0) {
    summaryParts.push(exploration.unsoldPortfolio
      .replace('{0:N0}', Number(s.UnsoldCartographyCredits || 0).toLocaleString(sectionLanguage))
      .replace('{1:N0}', Number(s.UnsoldExobiologyCredits || 0).toLocaleString(sectionLanguage)));
  }
  portfolioEl.textContent = summaryParts.join('  ·  ');
  portfolioEl.hidden = summaryParts.length === 0;

  const exoCard = document.getElementById('exobiologyTracker');
  const exo = s.ExobiologyTracker;
  if (exo && exo.SamplesCollected > 0 && exo.SamplesCollected < 3) {
    const pct = exo.RequiredDistanceMeters > 0
      ? Math.max(0, Math.min(100, (exo.CurrentDistanceMeters / exo.RequiredDistanceMeters) * 100))
      : 0;
    document.getElementById('exoTrackerTitle').textContent = exploration.exoTrackerTitle
      .replace('{0}', exo.Species || exploration.organicSpeciesFallback)
      .replace('{1}', exo.SamplesCollected);
    document.getElementById('exoTrackerDist').textContent = (exo.CanSampleNext ? exploration.exoTrackerReady : exploration.exoTrackerDistance)
      .replace('{0:N0}', Math.round(exo.CurrentDistanceMeters || 0).toLocaleString(sectionLanguage))
      .replace('{1:N0}', Number(exo.RequiredDistanceMeters || 500).toLocaleString(sectionLanguage));
    document.getElementById('exoTrackerBar').style.width = pct + '%';
    exoCard.hidden = false;
    renderWebExoRadar(exo);
  } else {
    exoCard.hidden = true;
  }
  renderWebSystemMap(payload.systemMap);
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
      ].forEach((value, index) => {
        const cell = document.createElement('td');
        const indicator = document.createElement('span');
        indicator.className = 'exploration-status';
        indicator.textContent = value === true ? '✓' : value === false ? '✗' : '—';
        indicator.style.color = value === true
          ? 'var(--hud-ok)'
          : value === false
            ? 'var(--hud-danger)'
            : 'var(--hud-muted)';
        indicator.title = index === 0 ? presentation.Discovery : presentation.Mapping;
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
  renderTableRows('explorationTableBody', milestones, eventColumns, exploration.milestonesEmpty);
  if (!webViewingHistoricalJournal) {
    webCurrentJournalEvents = events;
    renderTableRows('journalTableBody', events, eventColumns, exploration.journalEmpty);
  }
  if (!webJournalFilesLoaded) {
    webJournalFilesLoaded = true;
    refreshWebJournalFiles();
  }
  for (const id of ['explorationTableBody', 'journalTableBody']) {
    for (const row of document.getElementById(id).rows) {
      if (row.cells.length !== 3) continue;
      row.cells[0].style.fontFamily = 'Consolas,monospace';
      row.cells[0].style.color = 'var(--hud-muted)';
      row.cells[1].style.color = 'var(--hud-accent)';
      row.cells[1].style.fontWeight = '700';
    }
  }

  const autoCtxEl = document.getElementById('webAutoContextDeck');
  if (autoCtxEl && typeof payload.autoContextDeck === 'boolean')
    autoCtxEl.checked = payload.autoContextDeck;

  if (payload.autoContextDeck && payload.autoContextDeckTabId) {
    if (payload.autoContextDeckTabId !== lastWebAutoContextTabId) {
      lastWebAutoContextTabId = payload.autoContextDeckTabId;
      activeSectionByTab.set('tab-deck', payload.autoContextDeckTabId);
      lastDeckRenderKey = '';
    }
  } else {
    lastWebAutoContextTabId = '';
  }

  // Deck de controles
  if (Array.isArray(payload.deckTabs)) {
    renderCustomDeckTabs(payload.deckTabs);
  }
  document.body.classList.add('localized');
}

const filterCategoryKey = value => value && value.trim() ? value : '\u0001';
const marketCategoryKey = item => filterCategoryKey(item.Category?.trim() ? item.Category : item.DisplayCategory);

function updateFilterCategories(id, entries) {
  const select = document.getElementById(id);
  const selected = select.value;
  const oldLabel = select.selectedOptions[0]?.textContent;
  const categories = new Map();
  entries.forEach(([key, label]) => {
    if (!categories.has(key)) categories.set(key, label || '—');
  });
  if (selected && !categories.has(selected) && oldLabel) categories.set(selected, oldLabel);
  const options = [['', materialTranslations.allCategories], ...Array.from(categories)
    .sort((a, b) => a[1].localeCompare(b[1], sectionLanguage))];
  if (select.options.length === options.length &&
    options.every(([value, label], index) => select.options[index].value === value && select.options[index].textContent === label))
    return;
  select.replaceChildren(...options.map(([value, label]) => new Option(label, value)));
  select.value = selected;
}

function renderMarket(payload) {
  const items = payload.state.Market?.Items || [];
  document.getElementById('marketStatus').textContent = payload.operationsView.marketStatus;
  updateFilterCategories('marketCategoryFilter', items.map(item =>
    [marketCategoryKey(item), item.DisplayCategory]));
  const search = document.getElementById('marketSearch').value.trim().toLocaleLowerCase(sectionLanguage);
  const category = document.getElementById('marketCategoryFilter').value;
  const filtered = items.map((item, index) => ({ item, index })).filter(({ item }) =>
    (!search || [item.Name, item.DisplayName].some(value => (value || '').toLocaleLowerCase(sectionLanguage).includes(search))) &&
    (!category || marketCategoryKey(item) === category));
  document.getElementById('marketFilterStatus').textContent =
    operationsTranslations.filterCount.replace('{0}', filtered.length).replace('{1}', items.length);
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
  ], items.length ? operationsTranslations.filterNoMatches : operationsTranslations.marketEmpty);
}

function renderProfile(payload) {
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
    ? operationsTranslations.profileCount.replace('{0}', rows.length) : operationsTranslations.profileWaiting;
  updateFilterCategories('profileCategoryFilter', rows.map(row => [filterCategoryKey(row.CategoryId), row.Category]));
  const search = document.getElementById('profileSearch').value.trim().toLocaleLowerCase(sectionLanguage);
  const category = document.getElementById('profileCategoryFilter').value;
  const filtered = rows.filter(row =>
    (!search || [row.Category, row.Name, row.Value, row.SearchName]
      .some(value => (value || '').toLocaleLowerCase(sectionLanguage).includes(search))) &&
    (!category || filterCategoryKey(row.CategoryId) === category));
  document.getElementById('profileFilterStatus').textContent =
    operationsTranslations.filterCount.replace('{0}', filtered.length).replace('{1}', rows.length);
  renderTableRows('commanderProfileTableBody', filtered, [
    item => item.Category, item => item.Name, item => item.Value
  ], rows.length ? operationsTranslations.filterNoMatches : operationsTranslations.profileEmpty);
}

function renderMaterials(state) {
  const body = document.getElementById('materialsTableBody');
  const materials = state.MaterialsInventory || [];
  body.replaceChildren();

  const text = materialTranslations;
  document.getElementById('materialsStatus').textContent = !state.HasMaterialsTelemetry
    ? text.waiting
    : materials.length === 0
      ? text.empty
      : text.inventory.replace('{0}', materials.length);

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
    text.filtered.replace('{0}', filtered.length).replace('{1}', materials.length);

  if (!state.HasMaterialsTelemetry || materials.length === 0 || filtered.length === 0) {
    const row = document.createElement('tr');
    const cell = document.createElement('td');
    cell.colSpan = 5;
    cell.textContent = !state.HasMaterialsTelemetry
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
  let webSelectedMaterialId = window._webSelectedMaterialId || null;
  filtered.forEach(material => {
    const row = document.createElement('tr');
    row.style.cursor = 'pointer';
    if (webSelectedMaterialId && material.Id === webSelectedMaterialId)
      row.classList.add('current-system');
    row.addEventListener('click', () => {
      window._webSelectedMaterialId = material.Id;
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
}

const webDeckConfirmPending = new Map();
let lastWebAutoContextTabId = '';

function renderCustomDeckTabs(tabs) {
  const search = document.getElementById('deckSearch').value.trim().toLocaleLowerCase();
  const renderKey = JSON.stringify([sectionLanguage, 'customTabs', tabs, search]);
  if (renderKey === lastDeckRenderKey) return;
  lastDeckRenderKey = renderKey;

  const container = document.getElementById('deckContainer');
  container.replaceChildren();
  webDeckConfirmPending.clear();
  let renderedCount = 0;

  for (const tab of tabs) {
    const items = (tab.Buttons || []).filter(b =>
      !search || `${b.Label || ''} ${b.ActionId || ''} ${b.FormattedBind || ''} ${tab.Name || ''}`.toLocaleLowerCase().includes(search));
    if (items.length === 0 && search) continue;
    renderedCount++;

    const section = document.createElement('div');
    section.className = 'deck-category module-section';
    section.classList.toggle('active', activeSectionByTab.get('tab-deck') === tab.Id);
    section.dataset.sectionTitle = tab.Id;
    section.dataset.sectionLabel = tab.IsFavoritesTab ? `★ ${tab.Name}` : `${tab.Icon || '🎛'} ${tab.Name}`;
    const title = document.createElement('h4');
    title.textContent = section.dataset.sectionLabel;
    const grid = document.createElement('div');
    grid.style.display = 'flex';
    grid.style.flexWrap = 'wrap';
    grid.style.gap = '8px';

    for (const b of items) {
      const scale = Math.max(0.5, Math.min(4.0, Number(b.SizeScale || 1.0)));
      const btnW = Math.max(88, Math.min(680, Math.round(156 * scale)));
      const btnH = Math.max(72, Math.min(185, Math.round(88 * (0.70 + scale * 0.30))));

      const button = document.createElement('button');
      button.className = 'deck-button';
      button.style.flex = `0 1 ${btnW}px`;
      button.style.minWidth = `${Math.min(btnW, 130)}px`;
      button.style.minHeight = `${btnH}px`;
      if (b.IsActive) {
        button.style.borderColor = '#22C55E';
        button.style.background = 'rgba(34,197,94,0.22)';
        button.style.borderWidth = '2px';
      } else if (b.AccentHex) {
        button.style.borderColor = b.AccentHex;
        button.style.borderWidth = '2px';
      }

      const iconSpan = document.createElement('span');
      iconSpan.className = 'deck-icon';
      iconSpan.textContent = `${b.Icon || '⚡'}${b.IsFavorite && !tab.IsFavoritesTab ? ' ★' : ''}${b.RequireConfirmation ? ' ⚠' : ''}`;
      const titleSpan = document.createElement('span');
      titleSpan.className = 'deck-title';
      titleSpan.textContent = b.Label || b.ActionId;
      const bindSpan = document.createElement('span');
      bindSpan.className = 'deck-bind';
      bindSpan.textContent = b.IsActive ? `● ON · ${b.FormattedBind}` : b.FormattedBind;
      if (b.IsActive) bindSpan.style.color = '#22C55E';
      button.append(iconSpan, titleSpan, bindSpan);

      button.addEventListener('click', () => {
        if (b.RequireConfirmation) {
          const now = Date.now();
          const exp = webDeckConfirmPending.get(b.Id) || 0;
          if (now > exp) {
            webDeckConfirmPending.set(b.Id, now + 2500);
            titleSpan.textContent = deckTranslations.confirmTapAgain || '⚠ TAP AGAIN';
            button.style.borderColor = '#EF4444';
            setTimeout(() => {
              if ((webDeckConfirmPending.get(b.Id) || 0) <= Date.now()) {
                webDeckConfirmPending.delete(b.Id);
                titleSpan.textContent = b.Label || b.ActionId;
                button.style.borderColor = b.IsActive ? '#22C55E' : (b.AccentHex || '');
              }
            }, 2600);
            return;
          }
          webDeckConfirmPending.delete(b.Id);
          titleSpan.textContent = b.Label || b.ActionId;
          button.style.borderColor = b.IsActive ? '#22C55E' : (b.AccentHex || '');
        }
        sendCmd(b.ActionId);
      });
      grid.append(button);
    }

    section.append(title, grid);
    container.append(section);
  }

  if (renderedCount === 0) {
    const card = document.createElement('div');
    card.className = 'hud-card module-section active';
    card.dataset.sectionTitle = 'Controles';
    card.dataset.sectionLabel = deckTranslations.emptyTitle;
    const title = document.createElement('h3');
    title.textContent = deckTranslations.emptyTitle;
    const message = document.createElement('p');
    message.style.color = 'var(--hud-muted)';
    message.textContent = search ? deckTranslations.noSearch : deckTranslations.noBindings;
    card.append(title, message);
    container.append(card);
  }
  updateSectionTabs();
}

let activeWs = null;
let wsReconnectTimer = null;
let wsBackoffMs = 1500;
let wsEpoch = 0;

function clearWsReconnectTimer() {
  if (wsReconnectTimer) {
    clearTimeout(wsReconnectTimer);
    wsReconnectTimer = null;
  }
}

function setConnBadgeReconnectable(isReconnectable) {
  const badge = document.getElementById('connBadge');
  if (!badge) return;
  badge.classList.toggle('reconnectable', !!isReconnectable);
  if (isReconnectable) {
    badge.style.cursor = 'pointer';
    badge.onclick = () => {
      badge.onclick = null;
      badge.classList.remove('reconnectable');
      badge.style.cursor = '';
      wsBackoffMs = 1500;
      connectWs();
    };
  } else {
    badge.onclick = null;
    badge.style.cursor = '';
  }
}

function markWebWsBlocked() {
  clearWsReconnectTimer();
  connectionKey = 'blocked';
  const badge = document.getElementById('connBadge');
  if (!badge) return;
  setConnBadgeReconnectable(false);
  badge.textContent = (inputTranslations && inputTranslations.blocked) || 'BLOCKED';
  badge.style.color = 'var(--hud-danger)';
  badge.style.borderColor = 'var(--hud-danger)';
}

function scheduleWsReconnect() {
  if (connectionKey === 'blocked') return;
  clearWsReconnectTimer();
  const delay = wsBackoffMs;
  wsBackoffMs = Math.min(30000, Math.round(wsBackoffMs * 1.6));
  wsReconnectTimer = setTimeout(() => {
    wsReconnectTimer = null;
    connectWs();
  }, delay);
}

function connectWs() {
  clearWsReconnectTimer();
  if (activeWs) {
    try { activeWs.close(); } catch { }
    activeWs = null;
  }
  const myEpoch = ++wsEpoch;
  const proto = location.protocol === 'https:' ? 'wss:' : 'ws:';
  const ws = new WebSocket(`${proto}//${location.host}/ws`);
  activeWs = ws;
  const badge = document.getElementById('connBadge');

  ws.onopen = () => {
    if (myEpoch !== wsEpoch) {
      try { ws.close(); } catch { }
      return;
    }
    wsBackoffMs = 1500;
    connectionKey = 'connected';
    setConnBadgeReconnectable(false);
    badge.textContent = (inputTranslations && inputTranslations[connectionKey]) || 'WEB CONNECTED';
    badge.style.color = 'var(--hud-accent)';
    badge.style.borderColor = 'var(--hud-accent)';
  };
  ws.onmessage = (ev) => {
    if (myEpoch !== wsEpoch) return;
    try {
      const data = JSON.parse(ev.data);
      if (data && data.type === 'radio_spectrum' && Array.isArray(data.bands)) {
        applyWebLiveSpectrum('webRadioVisualizer', 'webRadioVizBars', data.bands);
        return;
      }
      if (data && data.type === 'ai_spectrum' && Array.isArray(data.bands)) {
        applyWebLiveSpectrum('webAiVisualizer', 'webAiVizBars', data.bands);
        return;
      }
      renderState(data);
    } catch (e) {
      console.error('Invalid state update:', e);
      reportWebClientError(e && e.message ? e.message : String(e), 'ws.onmessage', e && e.stack ? e.stack : '');
      document.body.classList.add('localized');
    }
  };
  ws.onclose = (ev) => {
    if (activeWs === ws) activeWs = null;
    if (myEpoch !== wsEpoch) return;
    badge.style.color = 'var(--hud-danger)';
    badge.style.borderColor = 'var(--hud-danger)';
    // Code 1008 (PolicyViolation) means the desktop host explicitly disconnected or blocked this client:
    // stop auto-reconnecting so the disconnect button actually keeps the client offline until manual reconnect.
    if (ev && ev.code === 1008) {
      connectionKey = 'disconnected';
      badge.textContent = (inputTranslations && inputTranslations.disconnected) || 'DISCONNECTED ↻';
      setConnBadgeReconnectable(true);
      fetch('/api/state', { cache: 'no-store' }).then(response => {
        if (myEpoch !== wsEpoch) return;
        if (response.status === 401)
          location.replace('/login');
        else if (response.status === 403)
          markWebWsBlocked();
      }, () => {});
      return;
    }
    setConnBadgeReconnectable(false);
    connectionKey = 'reconnecting';
    badge.textContent = (inputTranslations && inputTranslations[connectionKey]) || 'RECONNECTING';
    fetch('/api/state', { cache: 'no-store' }).then(response => {
      if (myEpoch !== wsEpoch) return;
      if (response.status === 401)
        location.replace('/login');
      else if (response.status === 403)
        markWebWsBlocked();
      else
        scheduleWsReconnect();
    }, () => {
      if (myEpoch === wsEpoch) scheduleWsReconnect();
    });
  };
}

fetch('/api/state', { cache: 'no-store' })
  .then(async r => {
    if (r.status === 401) {
      location.replace('/login');
      return null;
    }
    if (r.status === 403) {
      markWebWsBlocked();
      document.body.classList.add('localized');
      return null;
    }
    if (!r.ok) throw new Error(`HTTP ${r.status}`);
    return r.json();
  })
  .then(data => { if (data) renderState(data); })
  .catch(error => {
    console.error('Unable to load state:', error);
    reportWebClientError(error && error.message ? error.message : String(error), 'fetch(/api/state)', error && error.stack ? error.stack : '');
    document.body.classList.add('localized');
  });
setTimeout(() => { document.body.classList.add('localized'); }, 4000);
['materialSearch', 'materialCategoryFilter', 'materialRarityFilter'].forEach(id => {
  document.getElementById(id).addEventListener(id === 'materialSearch' ? 'input' : 'change', () => {
    if (lastPayload && lastPayload.state)
      renderMaterials(lastPayload.state);
  });
});
for (const [prefix, render] of [['market', renderMarket], ['profile', renderProfile]]) {
  for (const [suffix, event] of [['Search', 'input'], ['CategoryFilter', 'change']]) {
    document.getElementById(prefix + suffix).addEventListener(event, () => {
      if (lastPayload?.state && lastPayload.operationsView) render(lastPayload);
    });
  }
}
document.getElementById('deckSearch').addEventListener('input', () => {
  if (lastPayload && Array.isArray(lastPayload.deckTabs))
    renderCustomDeckTabs(lastPayload.deckTabs);
});

const webAiChatExportLines = [];

function appendWebAiChatBubble(who, msg) {
  const log = document.getElementById('webAiChatLog');
  if (!log || !msg) return;
  const ts = new Date().toLocaleTimeString();
  const isUser = String(who || '').toUpperCase() === 'CMDR';
  const bubble = document.createElement('div');
  bubble.className = isUser ? 'ai-chat-bubble user' : 'ai-chat-bubble covas';
  const meta = document.createElement('div');
  meta.className = 'ai-chat-bubble-meta';
  meta.textContent = `${who} · ${ts}`;
  const body = document.createElement('div');
  body.textContent = String(msg).trim();
  bubble.append(meta, body);
  let lastTap = 0;
  const copyThisBubble = () => copyWebQuickText(body.textContent || '');
  bubble.ondblclick = copyThisBubble;
  bubble.addEventListener('touchend', () => {
    const now = Date.now();
    if (now - lastTap <= 360) { lastTap = 0; copyThisBubble(); }
    else { lastTap = now; }
  }, { passive: true });
  log.append(bubble);
  log.scrollTop = log.scrollHeight;
  webAiChatExportLines.push(`[${ts}] ${who}: ${String(msg).trim()}`);
}

function copyWebAiChat() {
  if (!webAiChatExportLines.length) return;
  copyWebQuickText(webAiChatExportLines.join('\n\n'));
}
window.copyWebAiChat = copyWebAiChat;

function exportWebAiChat() {
  if (!webAiChatExportLines.length) return;
  const blob = new Blob(['# HUDnopy COVAS Chat Log\n\n' + webAiChatExportLines.join('\n\n')], { type: 'text/markdown;charset=utf-8' });
  const url = URL.createObjectURL(blob);
  const a = document.createElement('a');
  a.href = url;
  a.download = `HUDnopy-COVAS-${new Date().toISOString().slice(0, 10)}.md`;
  a.click();
  setTimeout(() => URL.revokeObjectURL(url), 1000);
}

async function postWebJson(url, payload) {
  const resp = await fetch(url, {
    method: 'POST',
    headers: { 'Content-Type': 'application/json' },
    body: JSON.stringify(payload ?? {})
  });
  if (resp.status === 401) {
    location.replace('/login');
    return { ok: false, success: false, message: 'HTTP 401' };
  }
  let data = null;
  try {
    data = await resp.json();
  } catch {
    data = { ok: false, success: false, message: `HTTP ${resp.status}` };
  }
  if (!resp.ok) {
    showToast(`⚠ ${data?.message || ('HTTP ' + resp.status)}`);
  }
  return data;
}

async function sendWebAiVision() {
  if (webAiBusy) return;
  const input = document.getElementById('webAiPrompt');
  const prompt = (input?.value || '').trim();
  if (input) input.value = '';
  const append = (who, msg) => appendWebAiChatBubble(who, msg);
  append('CMDR', prompt ? `👁 ${prompt}` : '👁');
  const btn = document.getElementById('btnWebAiVision');
  const sendBtn = document.getElementById('btnWebAiSend');
  webAiBusy = true;
  if (btn) btn.disabled = true;
  if (sendBtn) sendBtn.disabled = true;
  refreshWebRowDetailCovasButtonState();
  try {
    const data = await postWebJson('/api/ai/vision', { prompt });
    append('COVAS', data.reply || '---');
  } catch (err) {
    append('COVAS', String(err));
  } finally {
    webAiBusy = false;
    if (btn) btn.disabled = false;
    if (sendBtn) sendBtn.disabled = false;
    refreshWebRowDetailCovasButtonState();
  }
}

async function sendWebAiPrompt(overrideText, options) {
  if (webAiBusy) return;
  const input = document.getElementById('webAiPrompt');
  const prompt = (overrideText ?? input.value).trim();
  if (!prompt) return;
  if (overrideText === undefined || overrideText === null) {
    input.value = '';
  }
  const append = (who, msg) => appendWebAiChatBubble(who, msg);
  append('CMDR', prompt);
  const btn = document.getElementById('btnWebAiSend');
  webAiBusy = true;
  if (typeof refreshWebRowDetailCovasButtonState === 'function') refreshWebRowDetailCovasButtonState();
  if (btn) btn.disabled = true;
  try {
    const isHandsFree = !!(options && options.isHandsFree);
    const data = await postWebJson('/api/ai/ask', { prompt, isHandsFree });
    if (typeof data.reply === 'string' && data.reply.trim()) {
      append('COVAS', data.reply);
    }
    if (Array.isArray(data.proposals)) {
      renderWebCovasProposalPopup({ pendingAiProposals: data.proposals });
    }
  } catch (err) {
    append('COVAS', String(err));
  } finally {
    webAiBusy = false;
    if (btn) btn.disabled = false;
    if (typeof refreshWebRowDetailCovasButtonState === 'function') refreshWebRowDetailCovasButtonState();
  }
}

let webAiRecognition = null;
let webAiHandsFreeActive = false;
let webAiBusy = false;
let webHasMicrophone = true;

function refreshWebMicButtonsState() {
  const micBtn = document.getElementById('btnWebAiMic');
  const hfBtn = document.getElementById('btnWebAiHandsFree');
  if (!micBtn && !hfBtn) return;
  const autoDisable = lastPayload && typeof lastPayload.aiAutoDisableWhenNoMic === 'boolean'
    ? lastPayload.aiAutoDisableWhenNoMic
    : true;
  const disableForNoMic = autoDisable && !webHasMicrophone;
  const noMicTip = operationsTranslations?.aiNoMicTooltip || 'No microphone connected';
  if (disableForNoMic) {
    if (webAiHandsFreeActive) {
      webAiHandsFreeActive = false;
      if (webAiRecognition) { try { webAiRecognition.stop(); } catch { } }
      if (hfBtn) {
        hfBtn.textContent = '🎙';
        hfBtn.style.background = '';
        hfBtn.style.color = '';
      }
      if (typeof refreshWebRowDetailCovasButtonState === 'function') refreshWebRowDetailCovasButtonState();
    }
    if (micBtn) { micBtn.disabled = true; micBtn.title = noMicTip; }
    if (hfBtn) { hfBtn.disabled = true; hfBtn.title = noMicTip; }
  } else {
    if (micBtn) { micBtn.disabled = false; micBtn.title = operationsTranslations?.aiVoiceBtn || 'Speak'; }
    if (hfBtn) {
      hfBtn.disabled = false;
      hfBtn.title = webAiHandsFreeActive
        ? (operationsTranslations?.aiHandsFreeListening || 'Listening...')
        : (operationsTranslations?.aiHandsFreeBtn || 'Hands-free');
    }
  }
}

async function checkWebMicrophoneAvailability() {
  try {
    if (!navigator.mediaDevices || typeof navigator.mediaDevices.enumerateDevices !== 'function') {
      webHasMicrophone = true;
      refreshWebMicButtonsState();
      return;
    }
    const devices = await navigator.mediaDevices.enumerateDevices();
    if (Array.isArray(devices) && devices.length > 0) {
      webHasMicrophone = devices.some(d => d && d.kind === 'audioinput');
    } else {
      // Empty list usually means the browser is hiding devices until permission is granted (Safari/Firefox/Brave)
      webHasMicrophone = true;
    }
  } catch {
    webHasMicrophone = true;
  }
  refreshWebMicButtonsState();
}

if (navigator.mediaDevices && typeof navigator.mediaDevices.addEventListener === 'function') {
  navigator.mediaDevices.addEventListener('devicechange', () => { checkWebMicrophoneAvailability(); });
}

function openWebInaraCurrentSystem() {
  const sys = lastPayload?.state?.CurrentSystem;
  if (!sys) return;
  window.open(`https://inara.cz/elite/starsystem/?search=${encodeURIComponent(sys)}`, '_blank', 'noopener');
}

function detachWebAiRecognition() {
  const prev = webAiRecognition;
  webAiRecognition = null;
  if (!prev) return;
  prev.onresult = null;
  prev.onend = null;
  prev.onerror = null;
  try {
    if (typeof prev.abort === 'function') prev.abort();
    else prev.stop();
  } catch { }
}

function toggleWebAiHandsFree() {
  const SR = window.SpeechRecognition || window.webkitSpeechRecognition;
  if (!SR) { showToast(inputTranslations?.webSpeechUnsupported || 'Web Speech API is not supported in this browser'); return; }
  const btn = document.getElementById('btnWebAiHandsFree');
  const micBtn = document.getElementById('btnWebAiMic');
  if (webAiHandsFreeActive) {
    webAiHandsFreeActive = false;
    if (webAiHandsFreeRestartTimer) { clearTimeout(webAiHandsFreeRestartTimer); webAiHandsFreeRestartTimer = null; }
    detachWebAiRecognition();
    if (btn) {
      btn.textContent = '🎙';
      btn.style.background = '';
      btn.style.color = '';
      btn.title = operationsTranslations?.aiHandsFreeBtn || 'Hands-free';
    }
    if (typeof refreshWebRowDetailCovasButtonState === 'function') refreshWebRowDetailCovasButtonState();
    if (typeof setWebAiVisualizerListening === 'function') setWebAiVisualizerListening(false);
    return;
  }
  detachWebAiRecognition();
  if (micBtn) micBtn.textContent = '🎤';
  webAiHandsFreeActive = true;
  if (btn) {
    btn.textContent = '🟢';
    btn.style.background = 'var(--hud-accent)';
    btn.style.color = '#080A0E';
    btn.title = operationsTranslations?.aiHandsFreeListening || 'Listening...';
  }
  if (typeof refreshWebRowDetailCovasButtonState === 'function') refreshWebRowDetailCovasButtonState();
  if (typeof setWebAiVisualizerListening === 'function') setWebAiVisualizerListening(true);
  startWebAiHandsFreeLoop();
}

let webWakeWordFollowUpUntilMs = 0;
let webAiHandsFreeRestartTimer = null;

function scheduleWebAiHandsFreeRestart(delayMs) {
  if (!webAiHandsFreeActive) return;
  if (webAiHandsFreeRestartTimer) clearTimeout(webAiHandsFreeRestartTimer);
  webAiHandsFreeRestartTimer = setTimeout(() => {
    webAiHandsFreeRestartTimer = null;
    startWebAiHandsFreeLoop();
  }, delayMs);
}

function startWebAiHandsFreeLoop() {
  if (!webAiHandsFreeActive || webAiRecognition) return;
  if (webAiHandsFreeRestartTimer) { clearTimeout(webAiHandsFreeRestartTimer); webAiHandsFreeRestartTimer = null; }
  const SR = window.SpeechRecognition || window.webkitSpeechRecognition;
  if (!SR) return;
  const rec = new SR();
  webAiRecognition = rec;
  rec.lang = sectionLanguage || 'en-GB';
  rec.interimResults = false;
  let hadRecoverableError = false;
  rec.onresult = e => {
    if (webAiRecognition !== rec) return;
    const transcript = e.results?.[0]?.[0]?.transcript || '';
    if (!transcript) return;
    const requireWake = !!(lastPayload && lastPayload.aiRequireWakeWord);
    const followUpEnabled = !!(lastPayload && lastPayload.aiWakeWordFollowUpEnabled);
    const followUpSeconds = Math.max(5, Math.min(60, Number(lastPayload?.aiWakeWordFollowUpSeconds) || 15));
    const inFollowUp = followUpEnabled && Date.now() <= webWakeWordFollowUpUntilMs;
    const wakeWord = String((lastPayload && lastPayload.aiWakeWord) || 'COVAS').trim();
    if (requireWake && !inFollowUp && wakeWord) {
      const norm = s => s.normalize('NFD').replace(/[\u0300-\u036f]/g, '').toLowerCase().replace(/[^\p{L}\p{N}\s]/gu, ' ').replace(/\s+/g, ' ').trim();
      const nt = norm(transcript);
      const hasWake = nt.includes(norm(wakeWord));
      const explicitProposalCmd = !!activeWebCovasProposalId && /^((tout|alle)\s+)?(confirmar|confirma|aceptar|acepta|aplicar|aplica|cancelar|cancela|descartar|descarta|rechazar|confirm|accept|apply|cancel|dismiss|reject|confirmer|accepter|appliquer|annuler|bestatigen|akzeptieren|anwenden|abbrechen|verwerfen|aceitar|подтвердить|применить|отменить|отклонить)(\s+(todo|todos|todas|all|tudo|все))?$/.test(nt);
      if (!hasWake && !explicitProposalCmd) return;
    }
    if (requireWake && followUpEnabled) {
      webWakeWordFollowUpUntilMs = Date.now() + followUpSeconds * 1000;
    } else {
      webWakeWordFollowUpUntilMs = 0;
    }
    sendWebAiPrompt(transcript, { isHandsFree: true });
  };
  rec.onend = () => {
    if (webAiRecognition !== rec) return;
    webAiRecognition = null;
    if (webAiHandsFreeActive && !hadRecoverableError && !webAiHandsFreeRestartTimer)
      scheduleWebAiHandsFreeRestart(400);
  };
  rec.onerror = ev => {
    if (webAiRecognition !== rec) return;
    webAiRecognition = null;
    const errCode = ev && ev.error ? String(ev.error) : '';
    if (errCode === 'not-allowed' || errCode === 'service-not-allowed' || errCode === 'audio-capture') {
      if (webAiHandsFreeActive) toggleWebAiHandsFree();
      showToast(`⚠ ${errCode}`);
      return;
    }
    hadRecoverableError = true;
    if (webAiHandsFreeActive) scheduleWebAiHandsFreeRestart(1000);
  };
  try {
    rec.start();
  } catch (err) {
    if (webAiRecognition === rec) webAiRecognition = null;
    if (webAiHandsFreeActive) toggleWebAiHandsFree();
    showToast(`⚠ ${err?.message || 'Speech recognition failed'}`);
  }
}

function setWebAiVisualizerListening(active) {
  const aiBox = document.getElementById('webAiVisualizer');
  const aiBeacon = document.getElementById('webAiVizBeacon');
  const aiSub = document.getElementById('webAiVizSub');
  if (!aiBox || !aiBeacon || !aiSub) return;
  const fl = (lastPayload && (lastPayload.flightTranslations || lastPayload.flight)) || {};
  if (active) {
    aiBox.classList.add('active');
    aiBeacon.textContent = fl.vizListening || '● LISTENING';
    aiSub.textContent = fl.vizMicActive || 'Microphone active';
  } else {
    aiBox.classList.remove('active');
    aiBeacon.textContent = fl.vizStandby || '● STANDBY';
    aiSub.textContent = fl.vizCovasReady || 'COVAS ready';
  }
}

function toggleWebAiVoice() {
  const SR = window.SpeechRecognition || window.webkitSpeechRecognition;
  if (!SR) { showToast(inputTranslations?.webSpeechUnsupported || 'Web Speech API is not supported in this browser'); return; }
  if (webAiHandsFreeActive) toggleWebAiHandsFree();
  const btn = document.getElementById('btnWebAiMic');
  if (webAiRecognition) {
    detachWebAiRecognition();
    if (btn) btn.textContent = '🎤';
    setWebAiVisualizerListening(false);
    return;
  }
  const rec = new SR();
  webAiRecognition = rec;
  rec.lang = sectionLanguage || 'en-GB';
  rec.interimResults = false;
  if (btn) btn.textContent = '⏹';
  setWebAiVisualizerListening(true);
  rec.onresult = e => {
    if (webAiRecognition !== rec) return;
    const transcript = e.results?.[0]?.[0]?.transcript || '';
    if (transcript) sendWebAiPrompt(transcript);
  };
  rec.onend = () => {
    if (webAiRecognition !== rec) return;
    webAiRecognition = null;
    if (btn) btn.textContent = '🎤';
    if (!webAiHandsFreeActive) setWebAiVisualizerListening(false);
  };
  rec.onerror = () => {
    if (webAiRecognition !== rec) return;
    webAiRecognition = null;
    if (btn) btn.textContent = '🎤';
    if (!webAiHandsFreeActive) setWebAiVisualizerListening(false);
  };
  try {
    rec.start();
  } catch {
    if (webAiRecognition === rec) webAiRecognition = null;
    if (btn) btn.textContent = '🎤';
    if (!webAiHandsFreeActive) setWebAiVisualizerListening(false);
  }
}

const webTableQuerySeqByTarget = new Map();

async function runWebTableQuery(url, statusId, tbodyId, loadingText, itemsKey, rowHtmlFn, statusFormatter) {
  const status = document.getElementById(statusId);
  const tbody = document.getElementById(tbodyId);
  const seqKey = tbodyId || statusId;
  const mySeq = (webTableQuerySeqByTarget.get(seqKey) || 0) + 1;
  webTableQuerySeqByTarget.set(seqKey, mySeq);
  if (status) status.textContent = loadingText;
  if (tbody) tbody.innerHTML = '';
  try {
    const resp = await fetch(url);
    const data = await safeReadJson(resp);
    if (webTableQuerySeqByTarget.get(seqKey) !== mySeq) return null;
    if (!resp.ok) {
      const errMsg = data?.message || `HTTP ${resp.status}`;
      if (status) status.textContent = `⚠ ${errMsg}`;
      showToast(`⚠ ${errMsg}`);
      return null;
    }
    if (!data) return null;
    if (status) status.textContent = statusFormatter ? statusFormatter(data) : (data.message || '');
    const items = data[itemsKey];
    if (tbody && Array.isArray(items)) {
      tbody.innerHTML = items.map(rowHtmlFn).join('');
      const wrap = tbody.closest('.table-scroll');
      if (wrap) wrap.hidden = items.length === 0;
    }
    return data;
  } catch (err) {
    if (webTableQuerySeqByTarget.get(seqKey) !== mySeq) return null;
    if (status) status.textContent = `⚠ ${String(err)}`;
    showToast(`⚠ ${String(err)}`);
    return null;
  }
}

async function searchWebSpanshService(serviceKey) {
  await runWebTableQuery(
    `/api/spansh/nearest?service=${encodeURIComponent(serviceKey)}`,
    'webSpanshServiceStatus', 'webSpanshServiceTableBody', 'Spansh...', 'results',
    r => `<tr><td>${escapeHtml(r.systemName || '')}</td><td>${escapeHtml(r.stationName || '')}</td><td>${escapeHtml(r.distanceDisplay || '')}</td><td>${escapeHtml(r.landingPad || '')}</td></tr>`
  );
}

async function searchWebSpanshBodies() {
  const q = (document.getElementById('webSpanshBodyQuery')?.value || '').trim();
  await runWebTableQuery(
    `/api/spansh/bodies?query=${encodeURIComponent(q)}`,
    'webDeepSearchStatus', 'webDeepSearchTableBody', 'Spansh Bodies...', 'results',
    r => `<tr><td>${escapeHtml(r.bodyName || '')}</td><td>${escapeHtml(r.systemName || '')}</td><td>${escapeHtml(r.distanceDisplay || '')}</td><td>${escapeHtml(r.materialsSummary || r.subType || '')}</td></tr>`
  );
}

async function searchWebSpanshCarriers(service) {
  const sel = document.getElementById('webSpanshCarrierService');
  const chosen = service || (sel ? sel.value : 'Vista Genomics');
  await runWebTableQuery(
    `/api/spansh/carriers?service=${encodeURIComponent(chosen)}`,
    'webDeepSearchStatus', 'webDeepSearchTableBody', 'Spansh Carriers...', 'results',
    r => `<tr><td>${escapeHtml(r.callsign || '')}</td><td>${escapeHtml(r.systemName || '')}</td><td>${escapeHtml(r.distanceDisplay || '')}</td><td>${escapeHtml(r.servicesSummary || '')}</td></tr>`
  );
}

async function searchWebSpanshItem() {
  const query = (document.getElementById('webSpanshItemQuery')?.value || '').trim();
  const isShip = document.getElementById('webSpanshItemType')?.value === 'ship';
  const lyr = !!document.getElementById('webSpanshItemLyr')?.checked;
  await runWebTableQuery(
    `/api/spansh/item?query=${encodeURIComponent(query)}&isShip=${isShip}&lyr=${lyr}`,
    'webSpanshServiceStatus', 'webSpanshServiceTableBody', 'Spansh...', 'results',
    r => `<tr><td>${escapeHtml(r.systemName || '')}</td><td>${escapeHtml(r.stationName || '')}</td><td>${escapeHtml(r.distanceDisplay || '')}</td><td>${escapeHtml(r.landingPad || '')}</td></tr>`
  );
}

async function plotWebSpanshRoute() {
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

async function plotWebSpanshTrade() {
  await runWebTableQuery(
    '/api/spansh/trade',
    'webSpanshTradeStatus', 'webSpanshTradeTableBody', 'Spansh Trade...', 'hops',
    h => `<tr><td>${escapeHtml(String(h.hop || ''))}</td><td>${escapeHtml(h.routeDisplay || '')}</td><td>${escapeHtml(h.commodity || '')}</td><td>${escapeHtml(h.profitDisplay || '')}</td><td>${escapeHtml(h.distanceDisplay || '')}</td></tr>`
  );
}

async function searchWebSpanshMining() {
  const mineral = document.getElementById('webSpanshMiningMineral')?.value || 'Platinum';
  await runWebTableQuery(
    `/api/spansh/mining?mineral=${encodeURIComponent(mineral)}`,
    'webSpanshMiningStatus', 'webSpanshMiningTableBody', 'Spansh Mining...', 'results',
    r => `<tr><td>${escapeHtml(r.systemName || '')}</td><td>${escapeHtml(r.ringName || '')}</td><td>${escapeHtml(r.ringType || '')}</td><td>${escapeHtml(r.distanceDisplay || '')}</td><td>${escapeHtml(r.signals || '')}</td></tr>`
  );
}

async function searchWebColonisationSupplier() {
  await runWebTableQuery(
    '/api/spansh/colonisation',
    'webColonisationSupplierStatus', 'webColonisationSupplierTableBody', 'Spansh Colonisation...', 'results',
    r => `<tr><td>${escapeHtml(r.systemName || '')}</td><td>${escapeHtml(r.stationName || '')}</td><td>${escapeHtml(r.distanceDisplay || '')}</td><td>${escapeHtml(r.landingPad || '')}</td></tr>`,
    data => `${data.commodity ? data.commodity + ' — ' : ''}${data.message || ''}`
  );
}

async function fetchWebEdsmIntel() {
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

async function saveWebSystemNote() {
  const input = document.getElementById('webSystemNoteInput');
  if (!input) return;
  try {
    const data = await postWebJson('/api/system-note', { note: input.value || '' });
    if (data.success) showToast((inputTranslations?.webNoteSaved || 'Note saved ({0})').replace('{0}', data.system));
  } catch (err) {
    showToast(String(err));
  }
}

function updateWebSurfaceGuidance(stateArg) {
  const s = stateArg || (lastPayload && lastPayload.state);
  const guideEl = document.getElementById('webSurfaceGuidance');
  const tapeEl = document.getElementById('webSurfaceCompassTape');
  if (!guideEl) return;

  const tLat = parseFloat((document.getElementById('webTargetLat')?.value || '').replace(',', '.'));
  const tLon = parseFloat((document.getElementById('webTargetLon')?.value || '').replace(',', '.'));
  if (!Number.isFinite(tLat) || tLat < -90 || tLat > 90 || !Number.isFinite(tLon) || tLon < -180 || tLon > 180) {
    if (tapeEl) tapeEl.hidden = true;
    guideEl.textContent = flightTranslations?.surfaceGuidancePrompt || '';
    return;
  }

  if (!s || !s.HasLatLong || !Number.isFinite(s.Latitude) || !Number.isFinite(s.Longitude)) {
    if (tapeEl) tapeEl.hidden = true;
    guideEl.textContent = flightTranslations?.noSurface || '';
    return;
  }

  const toRad = Math.PI / 180;
  const lat1 = s.Latitude * toRad;
  const lat2 = tLat * toRad;
  const dLon = (tLon - s.Longitude) * toRad;
  const dLat = (tLat - s.Latitude) * toRad;
  const y = Math.sin(dLon) * Math.cos(lat2);
  const x = Math.cos(lat1) * Math.sin(lat2) - Math.sin(lat1) * Math.cos(lat2) * Math.cos(dLon);
  const rawBearing = ((Math.atan2(y, x) * 180 / Math.PI) + 360) % 360;
  const bearing = Number.isFinite(rawBearing) ? rawBearing : 0;
  const radius = Number.isFinite(s.PlanetRadius) && s.PlanetRadius > 1000 ? s.PlanetRadius : 1500000;
  const a = Math.sin(dLat / 2) ** 2 + Math.cos(lat1) * Math.cos(lat2) * Math.sin(dLon / 2) ** 2;
  const rawDistM = radius * 2 * Math.atan2(Math.sqrt(a), Math.sqrt(Math.max(0, 1 - a)));
  const distM = Number.isFinite(rawDistM) && rawDistM >= 0 ? rawDistM : 0;
  const distStr = distM >= 1000 ? `${(distM / 1000).toFixed(2)} km` : `${Math.round(distM)} m`;

  const rawHeading = Number.isFinite(s.Heading) ? s.Heading : 0;
  const heading = ((rawHeading % 360) + 360) % 360;
  const delta = (((bearing - heading + 540) % 360) + 360) % 360 - 180;
  const arrow = delta < -25 ? '◀◀' : delta < -4 ? '◀' : delta <= 4 ? '▲' : delta <= 25 ? '▶' : '▶▶';

  if (tapeEl) {
    const slots = 21;
    const center = Math.floor(slots / 2);
    const chars = Array(slots).fill('·');
    chars[center] = '│';
    const offset = Math.round(Math.max(-center, Math.min(center, delta / 9)));
    chars[center + offset] = '◆';
    const hdgPad = String(((Math.round(heading) % 360) + 360) % 360).padStart(3, '0');
    const brgPad = String(((Math.round(bearing) % 360) + 360) % 360).padStart(3, '0');
    tapeEl.textContent = `${arrow}  [${chars.join('')}]  HDG ${hdgPad}°  ▸  BRG ${brgPad}°`;
    tapeEl.hidden = false;
  }

  guideEl.textContent = `${arrow} ` + (flightTranslations?.surfaceGuidanceResult || '{0}° · {1}')
    .replace('{0}', Math.round(bearing))
    .replace('{1}', distStr);
}

document.getElementById('webTargetLat')?.addEventListener('input', () => updateWebSurfaceGuidance());
document.getElementById('webTargetLon')?.addEventListener('input', () => updateWebSurfaceGuidance());

function targetWebLastExoSample() {
  const s = lastPayload && lastPayload.state;
  const exo = s && s.ExobiologyTracker;
  if (!exo || typeof exo.LastSampleLatitude !== 'number' || typeof exo.LastSampleLongitude !== 'number') {
    showToast(inputTranslations?.webNoExoCoords || 'No exobiology sample coordinates.');
    return;
  }
  const latEl = document.getElementById('webTargetLat');
  const lonEl = document.getElementById('webTargetLon');
  if (latEl) latEl.value = exo.LastSampleLatitude.toFixed(4);
  if (lonEl) lonEl.value = exo.LastSampleLongitude.toFixed(4);
  if (typeof updateWebSurfaceGuidance === 'function') updateWebSurfaceGuidance();
}

async function saveWebSurfaceBookmark() {
  const labelEl = document.getElementById('webBookmarkLabel');
  const label = (labelEl?.value || '').trim();
  try {
    const data = await postWebJson('/api/surface/bookmarks', { action: 'add', label });
    if (data.success) {
      if (labelEl) labelEl.value = '';
      renderWebSurfaceBookmarks(data.bookmarks || []);
      showToast(inputTranslations?.webBookmarkSaved || 'Bookmark saved');
    } else {
      showToast(data.message || 'Error');
    }
  } catch (err) {
    showToast(String(err));
  }
}

async function deleteWebSurfaceBookmark(label) {
  try {
    const data = await postWebJson('/api/surface/bookmarks', { action: 'delete', label });
    if (data.success) renderWebSurfaceBookmarks(data.bookmarks || []);
  } catch { }
}

function navigateWebBookmark(lat, lon) {
  const latEl = document.getElementById('webTargetLat');
  const lonEl = document.getElementById('webTargetLon');
  if (latEl) latEl.value = Number(lat).toFixed(4);
  if (lonEl) lonEl.value = Number(lon).toFixed(4);
  if (typeof updateWebSurfaceGuidance === 'function') updateWebSurfaceGuidance();
}

function renderWebSurfaceBookmarks(bookmarks) {
  const tbody = document.getElementById('webSurfaceBookmarksTableBody');
  if (!tbody) return;
  tbody.innerHTML = (bookmarks || []).map(b => {
    const latRaw = Number(b.latitude ?? b.Latitude);
    const lonRaw = Number(b.longitude ?? b.Longitude);
    const lat = Number.isFinite(latRaw) ? latRaw : 0;
    const lon = Number.isFinite(lonRaw) ? lonRaw : 0;
    const lbl = b.label ?? b.Label ?? '';
    return `<tr><td>${escapeHtml(b.systemName ?? b.SystemName ?? '')}</td><td>${escapeHtml(b.bodyName ?? b.BodyName ?? '')}</td><td>${escapeHtml(lbl)}</td><td>${lat.toFixed(3)}, ${lon.toFixed(3)}</td><td><div class="bookmark-actions-cell"><button class="deck-button" style="min-height:38px;min-width:38px;padding:4px 10px;" onclick="event.stopPropagation();navigateWebBookmark(${lat},${lon})">🧭</button><button class="deck-button" style="min-height:38px;min-width:38px;padding:4px 10px;" onclick="event.stopPropagation();deleteWebSurfaceBookmark(decodeURIComponent('${encodeURIComponent(lbl).replace(/'/g, '%27')}'))">🗑</button></div></td></tr>`;
  }).join('');
}

async function runWebAiQuick(action) {
  const log = document.getElementById('webAiChatLog');
  if (action === 'clear') {
    try {
      await postWebJson('/api/ai/quick', { action: 'clear' });
      webAiChatExportLines.length = 0;
      if (log) log.replaceChildren();
    } catch (err) {
      showToast(`⚠ ${String(err)}`);
    }
    return;
  }
  if (webAiBusy) return;
  webAiBusy = true;
  const sendBtn = document.getElementById('btnWebAiSend');
  const visionBtn = document.getElementById('btnWebAiVision');
  if (sendBtn) sendBtn.disabled = true;
  if (visionBtn) visionBtn.disabled = true;
  refreshWebRowDetailCovasButtonState();
  try {
    appendWebAiChatBubble('CMDR', `⚡ ${action}`);
    const data = await postWebJson('/api/ai/quick', { action });
    appendWebAiChatBubble('COVAS', data.reply || '---');
  } catch (err) {
    appendWebAiChatBubble('COVAS', `⚠ ${err}`);
  } finally {
    webAiBusy = false;
    if (sendBtn) sendBtn.disabled = false;
    if (visionBtn) visionBtn.disabled = false;
    refreshWebRowDetailCovasButtonState();
  }
}

async function speakWebGalnet(stop) {
  try {
    await postWebJson('/api/galnet/speak', stop ? { stop: true } : { index: selectedGalnetIndex || 0 });
  } catch { }
}

let webViewingHistoricalJournal = false;
let webCurrentJournalEvents = [];
let webJournalFilesLoaded = false;
let webLastExpeditionMarkdown = '';
let lastWebServiceHealthSignature = '';
let lastWebIssuesSignature = '';

function statusHealthClass(status, enabled) {
  if (!enabled) return 'status-off';
  if (status === 'ok') return 'status-ok';
  if (status === 'error') return 'status-error';
  if (status === 'warn') return 'status-warn';
  return 'status-off';
}

let activeWebCovasProposalId = '';

function renderWebCovasProposalPopup(payload) {
  const popup = document.getElementById('webCovasProposalPopup');
  const tagEl = document.getElementById('webCovasProposalTag');
  const qEl = document.getElementById('webCovasProposalQuestion');
  const allBtn = document.getElementById('btnWebApplyAllCovasProposals');
  if (!popup || !qEl) return;
  const list = Array.isArray(payload?.pendingAiProposals) ? payload.pendingAiProposals : [];
  if (!list.length) {
    activeWebCovasProposalId = '';
    popup.hidden = true;
    if (allBtn) allBtn.hidden = true;
    return;
  }
  const next = list[0];
  activeWebCovasProposalId = next.Id || next.id || '';
  if (tagEl) tagEl.textContent = list.length > 1 ? `🤖 COVAS · 1/${list.length}` : '🤖 COVAS';
  if (allBtn) allBtn.hidden = list.length <= 1;
  qEl.textContent = next.QuestionSummary || next.questionSummary || '';
  popup.hidden = !activeWebCovasProposalId;
}

async function applyAllWebCovasProposals() {
  const btn = document.getElementById('btnWebApplyAllCovasProposals');
  if (btn) btn.disabled = true;
  try {
    const res = await postWebJson('/api/ai/config-proposal/apply-all', {});
    triggerWebHaptic(res.success ? 'confirm' : 'warn');
    showToast(res.success ? `✓ ${res.message || ''}` : `⚠ ${res.message || 'Error'}`);
    renderWebCovasProposalPopup({ pendingAiProposals: Array.isArray(res.pendingAiProposals) ? res.pendingAiProposals : [] });
  } catch (err) {
    showToast(`⚠ ${err}`);
  } finally {
    if (btn) btn.disabled = false;
  }
}
window.applyAllWebCovasProposals = applyAllWebCovasProposals;

async function applyWebCovasProposalPopup() {
  if (!activeWebCovasProposalId) return;
  const id = activeWebCovasProposalId;
  const btn = document.getElementById('btnWebApplyCovasProposal');
  if (btn) btn.disabled = true;
  try {
    const res = await postWebJson('/api/ai/config-proposal/apply', { id });
    triggerWebHaptic(res.success ? 'confirm' : 'warn');
    showToast(res.success ? `✓ ${res.message || ''}` : `⚠ ${res.message || 'Error'}`);
    renderWebCovasProposalPopup({ pendingAiProposals: Array.isArray(res.pendingAiProposals) ? res.pendingAiProposals : [] });
  } catch (err) {
    showToast(`⚠ ${err}`);
  } finally {
    if (btn) btn.disabled = false;
  }
}
window.applyWebCovasProposalPopup = applyWebCovasProposalPopup;

async function dismissWebCovasProposalPopup() {
  const id = activeWebCovasProposalId;
  if (!id) {
    renderWebCovasProposalPopup({ pendingAiProposals: [] });
    return;
  }
  try {
    const res = await postWebJson('/api/ai/config-proposal/dismiss', { id });
    renderWebCovasProposalPopup({ pendingAiProposals: Array.isArray(res.pendingAiProposals) ? res.pendingAiProposals : [] });
  } catch {
    renderWebCovasProposalPopup({ pendingAiProposals: [] });
  }
}
window.dismissWebCovasProposalPopup = dismissWebCovasProposalPopup;

function renderWebBottomStatusBar(payload) {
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
      const dp = (lastPayload && lastPayload.detailPopup) || {};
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
    if (sig !== lastWebServiceHealthSignature) {
      lastWebServiceHealthSignature = sig;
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
            const dp = (lastPayload && lastPayload.detailPopup) || {};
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
    if (sig !== lastWebIssuesSignature) {
      lastWebIssuesSignature = sig;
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
              const dp = (lastPayload && lastPayload.detailPopup) || {};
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

function onWebServiceHealthStripKeydown(event) {
  if (event && (event.key === 'Enter' || event.key === ' ')) {
    event.preventDefault();
    toggleWebServiceHealthOverlay();
  }
}

function toggleWebServiceHealthOverlay() {
  const overlay = document.getElementById('webServiceHealthOverlay');
  if (!overlay) return;
  closeWebIssuesOverlay();
  overlay.hidden = !overlay.hidden;
}

function closeWebServiceHealthOverlay() {
  const overlay = document.getElementById('webServiceHealthOverlay');
  if (overlay) overlay.hidden = true;
}

async function refreshWebServicesHealth() {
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

function toggleWebIssuesOverlay() {
  const overlay = document.getElementById('webIssuesOverlay');
  if (!overlay) return;
  closeWebServiceHealthOverlay();
  overlay.hidden = !overlay.hidden;
}

function closeWebIssuesOverlay() {
  const overlay = document.getElementById('webIssuesOverlay');
  if (overlay) overlay.hidden = true;
}

function buildAvionicsArcPath(cx, cy, r, startDeg, sweepDeg) {
  const clamped = Math.max(0.5, Math.min(359.5, sweepDeg));
  const sRad = (startDeg - 90) * Math.PI / 180;
  const eRad = (startDeg + clamped - 90) * Math.PI / 180;
  const x1 = (cx + r * Math.cos(sRad)).toFixed(1);
  const y1 = (cy + r * Math.sin(sRad)).toFixed(1);
  const x2 = (cx + r * Math.cos(eRad)).toFixed(1);
  const y2 = (cy + r * Math.sin(eRad)).toFixed(1);
  const large = clamped > 180 ? 1 : 0;
  return `M ${x1} ${y1} A ${r} ${r} 0 ${large} 1 ${x2} ${y2}`;
}

function buildWebVitalsSvg(hullPct, shieldsUp, fuelPct, cargoPct, modeTag, fuelLbl, cargoLbl, fl) {
  const t = (k, fb) => (fl && fl[k]) ? fl[k] : fb;
  const hullCol = hullPct <= 30 ? 'var(--hud-danger)' : (hullPct <= 65 ? 'var(--hud-accent)' : 'var(--hud-ok)');
  const shdCol = shieldsUp ? 'var(--hud-secondary)' : 'var(--hud-danger)';
  const fuelCol = fuelPct <= 15 ? 'var(--hud-danger)' : (fuelPct <= 35 ? 'var(--hud-accent)' : 'var(--hud-secondary)');
  const cargoCol = cargoPct >= 95 ? 'var(--hud-accent)' : 'var(--hud-ok)';
  const silD = modeTag === 'SRV'
    ? 'M 48,62 L 54,50 L 66,50 L 72,62 Z M 46,64 L 52,64 L 52,68 L 46,68 Z M 68,64 L 74,64 L 74,68 L 68,68 Z'
    : modeTag === 'FOOT'
      ? 'M 60,44 A 6,6 0 1 1 59.9,44 Z M 51,68 C 51,57 69,57 69,68 Z'
      : 'M 60,39 L 76,65 L 65,62 L 60,67 L 55,62 L 44,65 Z';
  const track = 'rgba(138,150,168,0.22)';
  const pctHalo = 'paint-order="stroke" stroke="rgba(4,8,14,0.94)" stroke-width="3.5" stroke-linejoin="round"';
  const subHalo = 'paint-order="stroke" stroke="rgba(4,8,14,0.9)" stroke-width="2.4" stroke-linejoin="round"';
  const fuelIconD = 'M 166,37 C 166,37 179,52 179,60 A 13,13 0 1 1 153,60 C 153,52 166,37 166,37 Z';
  const cargoIconD = 'M 262,40 L 276,48 L 276,64 L 262,72 L 248,64 L 248,48 Z M 248,48 L 262,56 L 276,48 M 262,56 L 262,72';
  return `<svg viewBox="0 0 320 116" width="640" height="232" style="max-width:100%;height:auto;display:block;">` +
    `<circle cx="60" cy="58" r="46" fill="none" stroke="${track}" stroke-width="5" />` +
    `<circle cx="60" cy="58" r="37" fill="none" stroke="${track}" stroke-width="6" />` +
    `<path d="${buildAvionicsArcPath(60, 58, 46, 210, 300)}" fill="none" stroke="${shdCol}" stroke-width="${shieldsUp ? 5 : 3}" stroke-linecap="round" ${shieldsUp ? '' : 'stroke-dasharray="4 4"'} />` +
    (hullPct > 0.5 ? `<path d="${buildAvionicsArcPath(60, 58, 37, 210, 300 * Math.min(100, Math.max(0, hullPct)) / 100)}" fill="none" stroke="${hullCol}" stroke-width="6" stroke-linecap="round" />` : '') +
    `<path d="${silD}" fill="var(--hud-accent)" fill-opacity="0.20" stroke="var(--hud-text)" stroke-opacity="0.28" stroke-width="0.85" />` +
    `<text x="60" y="58" text-anchor="middle" fill="var(--hud-text)" ${pctHalo} font-family="Consolas,monospace" font-size="13" font-weight="900">${Math.round(hullPct)}%</text>` +
    (shieldsUp ? `<text x="60" y="105" text-anchor="middle" fill="${shdCol}" font-family="Consolas,monospace" font-size="8.5" font-weight="700">${escapeHtml(t('gaugeShieldOn', 'SHD ON'))}</text>` : '') +
    `<path d="${buildAvionicsArcPath(166, 58, 38, 210, 300)}" fill="none" stroke="${track}" stroke-width="6" stroke-linecap="round" />` +
    (fuelPct > 0.5 ? `<path d="${buildAvionicsArcPath(166, 58, 38, 210, 300 * Math.min(100, Math.max(0, fuelPct)) / 100)}" fill="none" stroke="${fuelCol}" stroke-width="6" stroke-linecap="round" />` : '') +
    `<path d="${fuelIconD}" fill="${fuelCol}" fill-opacity="0.18" stroke="var(--hud-text)" stroke-opacity="0.26" stroke-width="0.85" />` +
    `<text x="166" y="58" text-anchor="middle" fill="var(--hud-text)" ${pctHalo} font-family="Consolas,monospace" font-size="13" font-weight="900">${Math.round(fuelPct)}%</text>` +
    `<text x="166" y="74" text-anchor="middle" fill="var(--hud-muted)" ${subHalo} font-family="Consolas,monospace" font-size="8.5" font-weight="700">${escapeHtml(t('gaugeFuel', 'FUEL'))}</text>` +
    `<text x="166" y="105" text-anchor="middle" fill="${fuelCol}" font-family="Consolas,monospace" font-size="8.5" font-weight="700">${escapeHtml(fuelLbl)}</text>` +
    `<path d="${buildAvionicsArcPath(262, 58, 38, 210, 300)}" fill="none" stroke="${track}" stroke-width="6" stroke-linecap="round" />` +
    (cargoPct > 0.5 ? `<path d="${buildAvionicsArcPath(262, 58, 38, 210, 300 * Math.min(100, Math.max(0, cargoPct)) / 100)}" fill="none" stroke="${cargoCol}" stroke-width="6" stroke-linecap="round" />` : '') +
    `<path d="${cargoIconD}" fill="${cargoCol}" fill-opacity="0.18" stroke="var(--hud-text)" stroke-opacity="0.26" stroke-width="0.85" />` +
    `<text x="262" y="58" text-anchor="middle" fill="var(--hud-text)" ${pctHalo} font-family="Consolas,monospace" font-size="13" font-weight="900">${Math.round(cargoPct)}%</text>` +
    `<text x="262" y="74" text-anchor="middle" fill="var(--hud-muted)" ${subHalo} font-family="Consolas,monospace" font-size="8.5" font-weight="700">${escapeHtml(t('gaugeCargo', 'CARGO'))}</text>` +
    `<text x="262" y="105" text-anchor="middle" fill="var(--hud-muted)" font-family="Consolas,monospace" font-size="8.5" font-weight="700">${escapeHtml(cargoLbl)}</text>` +
    `</svg>`;
}

function renderWebSegmentedBar(containerId, segments, totalOverride) {
  const host = document.getElementById(containerId);
  if (!host) return;
  const valid = (segments || []).filter(s => s && s.value > 0);
  if (!valid.length) {
    host.hidden = true;
    return;
  }
  const sum = valid.reduce((acc, s) => acc + s.value, 0);
  const total = totalOverride && totalOverride > sum ? totalOverride : sum;
  if (total <= 0) {
    host.hidden = true;
    return;
  }
  const palette = ['var(--hud-accent)', 'var(--hud-secondary)', 'var(--hud-ok)', '#FFCC00', '#BA68C8', 'var(--hud-danger)', 'var(--hud-muted)'];
  const slices = valid.map((s, idx) => {
    const col = s.color || palette[idx % palette.length];
    const pct = (s.value / total * 100).toFixed(1);
    return `<div class="seg-bar-slice" style="width:${pct}%;background:${col};" title="${escapeHtml(s.label)}: ${pct}%"></div>`;
  }).join('');
  const legend = valid.slice(0, 6).map((s, idx) => {
    const col = s.color || palette[idx % palette.length];
    const pct = Math.round(s.value / total * 100);
    return `<span class="seg-bar-legend-item"><span class="seg-bar-swatch" style="background:${col};"></span>${escapeHtml(s.label)} (${pct}%)</span>`;
  }).join('');
  host.innerHTML = `<div class="seg-bar-track">${slices}</div><div class="seg-bar-legend">${legend}</div>`;
  host.hidden = false;
}

function ensureWebVizBars(containerId, count) {
  const host = document.getElementById(containerId);
  if (!host || host.children.length === count) return;
  const html = [];
  for (let i = 0; i < count; i++) {
    const peak = 14 + Math.round(16 * Math.abs(Math.sin(i * 0.72 + 0.5)));
    const delay = ((i * 0.08) % 0.75).toFixed(2);
    const dur = (0.55 + (i % 5) * 0.11).toFixed(2);
    html.push(`<span class="audio-viz-bar" style="--eq-peak:${peak}px;animation-delay:-${delay}s;animation-duration:${dur}s;"></span>`);
  }
  host.innerHTML = html.join('');
}

let lastWebVitalsSig = '';
let lastWebRouteStripSig = '';

function renderWebAvionicsVisuals(payload) {
  const s = payload && payload.state;
  if (!s) return;
  const fl = (payload && payload.flightTranslations) || flightTranslations || {};
  const t = (k, fb) => (fl && fl[k]) ? fl[k] : fb;
  const langKey = sectionLanguage || '';

  const rawHull = typeof s.HullHealth === 'number' && Number.isFinite(s.HullHealth) ? s.HullHealth : 0;
  const hullPct = s.HasHullTelemetry ? Math.min(100, Math.max(0, rawHull)) : 0;
  const fuelCap = Number(s.FuelMax) || 0;
  const fuelPct = fuelCap > 0 ? Math.min(100, Math.max(0, (Number(s.FuelMain) || 0) / fuelCap * 100)) : 0;
  const cargoCap = Number(s.CargoCapacity) || 0;
  const cargoUsed = Number(s.CargoUsed) || 0;
  const cargoPct = cargoCap > 0 ? Math.min(100, Math.max(0, cargoUsed / cargoCap * 100)) : 0;
  const modeTag = s.InSRV ? 'SRV' : (s.OnFoot ? 'FOOT' : 'SHIP');
  const fuelLbl = fuelCap > 0 ? `${(Number(s.FuelMain) || 0).toFixed(1)}/${fuelCap.toFixed(0)}t` : '---';
  const cargoLbl = cargoCap > 0 ? `${cargoUsed}/${cargoCap}t` : `${cargoUsed}t`;

  const vitalsSig = `${langKey}|${hullPct.toFixed(0)}|${!!s.ShieldsUp}|${fuelPct.toFixed(0)}|${cargoPct.toFixed(0)}|${modeTag}|${fuelLbl}|${cargoLbl}`;
  if (vitalsSig !== lastWebVitalsSig) {
    lastWebVitalsSig = vitalsSig;
    const svg = buildWebVitalsSvg(hullPct, !!s.ShieldsUp, fuelPct, cargoPct, modeTag, fuelLbl, cargoLbl, fl);
    const dashHost = document.getElementById('webDashVitals');
    const flightHost = document.getElementById('webFlightVitals');
    if (dashHost) dashHost.innerHTML = svg;
    if (flightHost) flightHost.innerHTML = svg;
  }

  const annHost = document.getElementById('webAnnunciatorGrid');
  if (annHost) {
    const tiles = [
      [t('annGear', 'GEAR'), !!s.LandingGearDown, 'active-ok'],
      [t('annCargo', 'CARGO'), !!s.CargoScoopDeployed, 'active-warn'],
      [t('annHardpoints', 'HARDPTS'), !!s.HardpointsDeployed, 'active-danger'],
      [t('annSilent', 'SILENT'), !!s.SilentRunning, 'active-danger'],
      [t('annFaOff', 'FA-OFF'), !!s.FlightAssistOff, 'active-warn'],
      [t('annNight', 'NIGHT'), !!s.NightVision, 'active-ok'],
      [t('annLights', 'LIGHTS'), !!s.LightsOn, 'active-ok'],
      [t('annScoop', 'SCOOP'), !!s.ScoopingFuel, 'active-ok'],
      [t('annMassLock', 'MASS LCK'), !!s.FsdMassLocked, 'active-warn'],
      [t('annOverheat', 'OVERHEAT'), !!s.OverHeating, 'active-danger']
    ];
    annHost.innerHTML = tiles.map(([lbl, on, cls]) => `<span class="annunciator-tile ${on ? cls : ''}">${escapeHtml(lbl)}</span>`).join('');
  }

  const hsiHost = document.getElementById('webSurfaceHsi');
  if (hsiHost) {
    const hasHdg = s.HasLatLong && Number.isFinite(s.Heading);
    const hdg = hasHdg ? s.Heading : 0;
    const cx = 64, cy = 64, r = 52;
    const cN = t('compassNorth', 'N'), cE = t('compassEast', 'E'), cS = t('compassSouth', 'S'), cW = t('compassWest', 'W');
    let ticks = '';
    for (let deg = 0; deg < 360; deg += 30) {
      const rad = (deg - hdg - 90) * Math.PI / 180;
      const maj = deg % 90 === 0;
      const r1 = r - (maj ? 9 : 5);
      ticks += `<line x1="${(cx + r1 * Math.cos(rad)).toFixed(1)}" y1="${(cy + r1 * Math.sin(rad)).toFixed(1)}" x2="${(cx + r * Math.cos(rad)).toFixed(1)}" y2="${(cy + r * Math.sin(rad)).toFixed(1)}" stroke="${maj ? 'var(--hud-accent)' : 'rgba(138,150,168,0.5)'}" stroke-width="${maj ? 1.6 : 1}" />`;
      if (maj) {
        const card = deg === 0 ? cN : deg === 90 ? cE : deg === 180 ? cS : cW;
        ticks += `<text x="${(cx + (r - 16) * Math.cos(rad)).toFixed(1)}" y="${(cy + (r - 16) * Math.sin(rad) + 3.5).toFixed(1)}" text-anchor="middle" fill="${deg === 0 ? 'var(--hud-accent)' : 'var(--hud-text)'}" font-family="Consolas,monospace" font-size="9.5" font-weight="700">${escapeHtml(card)}</text>`;
      }
    }
    hsiHost.innerHTML = `<svg viewBox="0 0 128 128" width="128" height="128" style="display:block;">` +
      `<circle cx="${cx}" cy="${cy}" r="${r}" fill="#070A0F" stroke="var(--hud-accent)" stroke-opacity="0.55" stroke-width="1.4" />` +
      ticks +
      `<polygon points="${cx},${cy - r - 2} ${cx - 5},${cy - r + 5} ${cx + 5},${cy - r + 5}" fill="var(--hud-secondary)" />` +
      `<text x="${cx}" y="${cy + 4}" text-anchor="middle" fill="var(--hud-text)" font-family="Consolas,monospace" font-size="12" font-weight="900">${hasHdg ? String(Math.round(hdg)).padStart(3, '0') + '°' : '---°'}</text>` +
      `</svg>`;
  }

  const stripHost = document.getElementById('webRouteFlightStrip');
  if (stripHost) {
    const route = Array.isArray(s.NavRoute) ? s.NavRoute.slice(0, 14) : [];
    const stripSig = `${langKey}|` + route.map(r => `${r.Index}:${r.StarClass}:${r.IsCurrentSystem}`).join('|');
    if (stripSig !== lastWebRouteStripSig) {
      lastWebRouteStripSig = stripSig;
      if (!route.length) {
        stripHost.hidden = true;
      } else {
        const starColor = c => {
          if (c === 'O' || c === 'B') return '#82C3FF';
          if (c === 'A') return '#E1F0FF';
          if (c === 'F') return '#FFF6BE';
          if (c === 'G') return '#FFD65C';
          if (c === 'K') return '#FF9A38';
          if (c === 'M') return '#FF5C40';
          if (c === 'N' || c === 'D') return '#00E5FF';
          return '#965F7D';
        };
        const fuelTip = t('routeFuelStar', 'Fuel star');
        const noFuelTip = t('routeNonScoopable', 'Non-scoopable');
        stripHost.innerHTML = route.map((wp, idx) => {
          const line = idx > 0 ? '<span class="route-node-line"></span>' : '';
          const cls = `route-node-dot${wp.IsFuelStar ? '' : ' non-scoop'}${wp.IsCurrentSystem ? ' current' : ''}`;
          return `<span class="route-node-wrap">${line}<span class="route-node-col" title="${escapeHtml(wp.StarSystem || '')} (${escapeHtml(wp.StarClass || '?')}) · ${escapeHtml(wp.IsFuelStar ? fuelTip : noFuelTip)}">` +
            `<span class="${cls}" style="background:${starColor(wp.StarClass)};">${escapeHtml(wp.StarClass || '?')}</span>` +
            `<span class="route-node-lbl">#${wp.Index}${wp.IsFuelStar ? '⛽' : ''}</span></span></span>`;
        }).join('');
        stripHost.hidden = false;
      }
    }
  }

  const bgsFacs = (Array.isArray(s.SystemFactions) ? s.SystemFactions : [])
    .filter(f => (f.InfluencePercent || 0) > 0)
    .sort((a, b) => (b.InfluencePercent || 0) - (a.InfluencePercent || 0))
    .slice(0, 6)
    .map(f => ({ label: f.Name, value: f.InfluencePercent }));
  renderWebSegmentedBar('webBgsStackedBar', bgsFacs, 100);

  const refinedList = s.MiningSession && Array.isArray(s.MiningSession.RefinedByMineral)
    ? s.MiningSession.RefinedByMineral : [];
  const miningSegs = refinedList
    .filter(m => (Number(m.Tons) || 0) > 0)
    .sort((a, b) => (Number(b.Tons) || 0) - (Number(a.Tons) || 0))
    .slice(0, 6)
    .map(m => ({ label: m.Mineral, value: Number(m.Tons) || 0 }));
  renderWebSegmentedBar('webMiningRefinedBar', miningSegs, null);

  const colRes = s.Colonisation && Array.isArray(s.Colonisation.Resources) ? s.Colonisation.Resources : [];
  if (colRes.length > 0) {
    const req = colRes.reduce((a, r) => a + Math.max(0, r.RequiredAmount || 0), 0);
    const prov = colRes.reduce((a, r) => a + Math.max(0, Math.min(r.ProvidedAmount || 0, r.RequiredAmount || 0)), 0);
    renderWebSegmentedBar('webColonisationBar', [{ label: t('colonisationDelivered', 'Delivered'), value: prov, color: 'var(--hud-ok)' }], Math.max(req, 1));
  } else {
    renderWebSegmentedBar('webColonisationBar', [], null);
  }

  const cargoSegs = (Array.isArray(s.CargoInventory) ? s.CargoInventory : [])
    .filter(c => (c.Count || 0) > 0)
    .sort((a, b) => (b.Count || 0) - (a.Count || 0))
    .slice(0, 6)
    .map(c => ({ label: c.DisplayName || c.Name, value: c.Count }));
  renderWebSegmentedBar('webCargoHoldBar', cargoSegs, cargoCap > 0 ? cargoCap : null);

  // Streaming Radio & COVAS AI Spectrum Equalizer Visualizers
  ensureWebVizBars('webRadioVizBars', 24);
  ensureWebVizBars('webAiVizBars', 18);
  const radioBox = document.getElementById('webRadioVisualizer');
  const radioBeacon = document.getElementById('webRadioVizBeacon');
  const radioSub = document.getElementById('webRadioVizSub');
  const rs = payload.radioStatus;
  if (radioBox && radioBeacon && radioSub) {
    const playing = !!(rs && (rs.IsPlaying || rs.isPlaying));
    const ducked = !!(rs && (rs.IsDucked || rs.isDucked));
    radioBox.classList.toggle('active', playing);
    radioBox.classList.toggle('ducked', playing && ducked);
    if (!playing) {
      radioBox.classList.remove('live-fft');
      const barsHost = document.getElementById('webRadioVizBars');
      if (barsHost) {
        for (let i = 0; i < barsHost.children.length; i++)
          barsHost.children[i].style.height = '4px';
      }
    }
    radioBeacon.textContent = playing ? (ducked ? t('vizDucked', '● DUCKED') : t('vizOnAir', '● ON AIR')) : t('vizStandby', '● STANDBY');
    radioSub.textContent = playing ? (rs.NowPlaying || rs.nowPlaying || rs.StationName || rs.stationName || rs.StatusMessage || rs.statusMessage || '') : t('vizNoStream', 'No active stream');
  }
  const aiBeacon = document.getElementById('webAiVizBeacon');
  const aiSub = document.getElementById('webAiVizSub');
  const aiBox = document.getElementById('webAiVisualizer');
  if (aiBox && aiBeacon && aiSub && !aiBox.classList.contains('active')) {
    aiBeacon.textContent = t('vizStandby', '● STANDBY');
    aiSub.textContent = t('vizCovasReady', 'COVAS ready');
  }
}

async function toggleSelectedWebMaterialWishlist() {
  const materialId = window._webSelectedMaterialId;
  if (!materialId) {
    showToast(materialTranslations?.wishlistToggle || 'Select a material row first');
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

async function toggleWebAutoContextDeck(enabled) {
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

function parseCsvRow(line) {
  const cols = [];
  let cur = '';
  let inQuotes = false;
  for (let i = 0; i < line.length; i++) {
    const ch = line[i];
    if (ch === '"') {
      if (inQuotes && line[i + 1] === '"') {
        cur += '"';
        i++;
      } else {
        inQuotes = !inQuotes;
      }
    } else if (ch === ',' && !inQuotes) {
      cols.push(cur.trim());
      cur = '';
    } else {
      cur += ch;
    }
  }
  cols.push(cur.trim());
  return cols;
}

function importWebSpanshCsv(input) {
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

async function resetWebSessionStats() {
  try {
    const resp = await fetch('/api/session/reset', { method: 'POST' });
    if (resp.status === 401) { location.replace('/login'); return; }
    if (!resp.ok) { showToast(`⚠ HTTP ${resp.status}`); return; }
    showToast(dashboardTranslations?.sessionReset || 'Session reset');
  } catch (err) {
    showToast(`⚠ ${String(err)}`);
  }
}

async function refreshWebJournalFiles() {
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
    liveOpt.textContent = operationsTranslations?.journalLiveSession || 'Live session';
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

let webJournalHistorySeq = 0;

async function onWebJournalHistoryChange() {
  const sel = document.getElementById('webJournalHistorySelect');
  if (!sel) return;
  const file = sel.value || '';
  webViewingHistoricalJournal = Boolean(file);
  const mySeq = ++webJournalHistorySeq;
  try {
    const url = file ? `/api/journal/events?file=${encodeURIComponent(file)}` : '/api/journal/events';
    const resp = await fetch(url);
    const data = await safeReadJson(resp);
    if (mySeq !== webJournalHistorySeq || Boolean(file) !== webViewingHistoricalJournal) return;
    if (resp.ok && data && data.success && Array.isArray(data.events)) {
      webCurrentJournalEvents = data.events;
      const eventColumns = [ev => ev.Timestamp, ev => ev.EventType, ev => ev.Summary];
      renderTableRows('journalTableBody', data.events, eventColumns, explorationTranslations?.journalEmpty || '');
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

function exportWebJournal(format) {
  const rows = webCurrentJournalEvents || [];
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

function exportWebExpeditionMarkdown() {
  if (!webLastExpeditionMarkdown) return;
  const blob = new Blob([webLastExpeditionMarkdown], { type: 'text/markdown;charset=utf-8' });
  const a = document.createElement('a');
  a.href = URL.createObjectURL(blob);
  a.download = 'hudnopy-expedition-report.md';
  a.click();
  setTimeout(() => URL.revokeObjectURL(a.href), 1000);
}

async function analyzeWebExpedition() {
  const el = document.getElementById('webExpeditionSummary');
  const mdBtn = document.getElementById('btnWebExportExpeditionMd');
  if (!el) return;
  el.hidden = false;
  el.textContent = inputTranslations?.webAnalyzingJournals || 'Analyzing journals...';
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
      webLastExpeditionMarkdown = data.markdown || '';
      if (mdBtn) mdBtn.disabled = !webLastExpeditionMarkdown;
    }
  } catch (err) {
    el.textContent = String(err);
  }
}

async function resetWebCombatSession() {
  try {
    const resp = await fetch('/api/combat/reset', { method: 'POST' });
    if (resp.status === 401) { location.replace('/login'); return; }
    if (!resp.ok) { showToast(`⚠ HTTP ${resp.status}`); return; }
    showToast(inputTranslations?.webCombatReset || 'Combat session reset');
  } catch (err) {
    showToast(`⚠ ${String(err)}`);
  }
}

async function resetWebMiningSession() {
  try {
    const resp = await fetch('/api/mining/reset', { method: 'POST' });
    if (resp.status === 401) { location.replace('/login'); return; }
    if (!resp.ok) { showToast(`⚠ HTTP ${resp.status}`); return; }
    showToast(inputTranslations?.webMiningReset || 'Mining session reset');
  } catch (err) {
    showToast(`⚠ ${String(err)}`);
  }
}

async function saveWebMiningFilter() {
  const targets = document.getElementById('webMiningTargets')?.value || '';
  const minPercent = parseInt(document.getElementById('webMiningMinPercent')?.value || '25', 10) || 25;
  try {
    const res = await postWebJson('/api/mining/filter', { targets, minPercent });
    if (res && res.success !== false)
      showToast(inputTranslations?.webMiningFilterApplied || 'Mining filter applied');
  } catch (err) {
    showToast(`⚠ ${String(err)}`);
  }
}

async function updateWebWishlist(action) {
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

function findWebWishlistTrader() {
  const navBtn = document.querySelector('nav.tabs button[onclick*="\'nav\'"]');
  if (navBtn) switchTab('nav', navBtn);
  const sec = document.querySelector('#tab-nav .module-section[data-section-key="spansh-services"]');
  if (sec) {
    document.querySelectorAll('#tab-nav .module-section').forEach(el => el.classList.toggle('active', el === sec));
    activeSectionByTab.set('tab-nav', sec.dataset.sectionTitle || null);
    updateSectionTabs();
  }
  searchWebSpanshService('material_trader');
}

function renderWebShipLockerFilter() {
  const items = Array.isArray(window.__lastUnifiedOnFoot) ? window.__lastUnifiedOnFoot : [];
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
  ], (operationsTranslations && operationsTranslations.backpackEmpty) || '');
}

async function fetchWebNearestDssa() {
  await runWebTableQuery(
    '/api/dssa/nearest',
    'webDeepSearchStatus', 'webDeepSearchTableBody', 'EDAstro DSSA...', 'carriers',
    c => `<tr><td>${escapeHtml((c.callsign || '') + ' ' + (c.name || ''))}</td><td>${escapeHtml(c.systemName || '')}</td><td>${escapeHtml(c.distanceDisplay || '')}</td><td>${escapeHtml(c.region || '')}</td></tr>`
  );
}

async function searchWebArdentMarket() {
  const commodity = (document.getElementById('webArdentCommodity')?.value || '').trim();
  const mode = document.getElementById('webArdentMode')?.value || 'sell';
  await runWebTableQuery(
    `/api/ardent/market?commodity=${encodeURIComponent(commodity)}&mode=${encodeURIComponent(mode)}`,
    'webArdentStatus', 'webArdentTableBody', 'Ardent Insight...', 'offers',
    o => `<tr><td>${escapeHtml(o.systemName || '')}</td><td>${escapeHtml(o.stationName || '')}</td><td>${escapeHtml(o.priceDisplay || '')}</td><td>${escapeHtml(o.quantityDisplay || '')}</td><td>${escapeHtml(o.maxLandingPad || '')}</td><td>${escapeHtml(o.distanceDisplay || '')}</td></tr>`
  );
}

async function refreshWebEliteBgs() {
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

function sanitizeWebInput(raw, mode) {
  if (!raw) return '';
  if (mode === 'int') return raw.replace(/[^0-9]/g, '');
  let out = '';
  let hasSep = false;
  for (let i = 0; i < raw.length; i++) {
    const ch = raw[i];
    if (mode === 'decimal' && ch === '-' && out.length === 0) {
      out += ch;
    } else if (ch >= '0' && ch <= '9') {
      out += ch;
    } else if ((ch === '.' || ch === ',') && !hasSep) {
      hasSep = true;
      out += '.';
    }
  }
  return out;
}

function initWebInputConstraints() {
  const inputs = document.querySelectorAll('input[data-input-mode]');
  const navKeys = new Set(['Backspace', 'Delete', 'Tab', 'Escape', 'Enter', 'ArrowLeft', 'ArrowRight', 'ArrowUp', 'ArrowDown', 'Home', 'End']);
  inputs.forEach(input => {
    const mode = input.dataset.inputMode;
    const allowEmpty = input.dataset.allowEmpty === 'true';
    const minAttr = input.dataset.min ?? input.min;
    const maxAttr = input.dataset.max ?? input.max;
    const min = minAttr !== undefined && minAttr !== '' ? Number(minAttr) : NaN;
    const max = maxAttr !== undefined && maxAttr !== '' ? Number(maxAttr) : NaN;

    input.addEventListener('keydown', e => {
      if (e.ctrlKey || e.metaKey || e.altKey || navKeys.has(e.key) || e.key === 'Unidentified') return;
      const start = input.selectionStart ?? input.value.length;
      const end = input.selectionEnd ?? input.value.length;
      const candidate = input.value.slice(0, start) + e.key + input.value.slice(end);
      const sanitized = sanitizeWebInput(candidate, mode);
      if (sanitized !== candidate.replace(',', '.')) {
        e.preventDefault();
      }
    });

    input.addEventListener('input', () => {
      const sanitized = sanitizeWebInput(input.value, mode);
      if (input.value !== sanitized) {
        const pos = input.selectionStart ?? sanitized.length;
        input.value = sanitized;
        if (typeof input.setSelectionRange === 'function') {
          const clampedPos = Math.min(pos, sanitized.length);
          input.setSelectionRange(clampedPos, clampedPos);
        }
      }
    });

    input.addEventListener('blur', () => {
      const raw = sanitizeWebInput((input.value || '').trim(), mode);
      if (!raw || raw === '-' || raw === '.' || raw === '-.') {
        const fallback = allowEmpty ? '' : (!Number.isNaN(min) ? String(min) : '');
        if (input.value !== fallback) {
          input.value = fallback;
          input.dispatchEvent(new Event('input', { bubbles: true }));
        }
        return;
      }
      let num = Number(raw);
      if (Number.isNaN(num)) {
        input.value = allowEmpty ? '' : (!Number.isNaN(min) ? String(min) : '');
        input.dispatchEvent(new Event('input', { bubbles: true }));
        return;
      }
      if (mode === 'int') num = Math.round(num);
      if (!Number.isNaN(min) && num < min) num = min;
      if (!Number.isNaN(max) && num > max) num = max;
      const formatted = String(num);
      if (input.value !== formatted) {
        input.value = formatted;
        input.dispatchEvent(new Event('input', { bubbles: true }));
      }
    });
  });
}

let lastWebSystemMapSig = '';

function renderWebExoRadar(exo) {
  const canvas = document.getElementById('webExoRadarCanvas');
  if (!canvas || !exo) return;
  const ctx = canvas.getContext('2d');
  if (!ctx) return;

  const w = canvas.width;
  const h = canvas.height;
  const cx = w / 2;
  const cy = h / 2;
  const maxR = Math.min(cx, cy) - 10;
  ctx.clearRect(0, 0, w, h);

  const rawReq = Number(exo.RequiredDistanceMeters);
  const req = Math.max(50, Number.isFinite(rawReq) && rawReq > 0 ? rawReq : 500);
  const points = Array.isArray(exo.SamplePoints) ? exo.SamplePoints : [];
  let maxDist = req * 1.65;
  for (const p of points) {
    if (!p) continue;
    const dist = Number(p.DistanceMeters);
    const rx = Number(p.RelativeX);
    const ry = Number(p.RelativeY);
    const relDist = Number.isFinite(rx) && Number.isFinite(ry) ? Math.hypot(rx, ry) : 0;
    const pointExtent = Math.max(Number.isFinite(dist) ? dist : 0, relDist);
    if (pointExtent * 1.15 > maxDist) maxDist = pointExtent * 1.15;
  }
  const pxPerM = maxR / maxDist;
  const minCircleR = req * pxPerM;

  // Concentric range rings
  ctx.strokeStyle = 'rgba(255,255,255,0.12)';
  ctx.lineWidth = 1;
  ctx.setLineDash([3, 3]);
  for (const frac of [0.33, 0.66, 1.0]) {
    ctx.beginPath();
    ctx.arc(cx, cy, maxR * frac, 0, Math.PI * 2);
    ctx.stroke();
  }
  // Exact minimum CCR distance ring centered on player
  ctx.strokeStyle = 'rgba(255, 200, 80, 0.48)';
  ctx.lineWidth = 1.2;
  ctx.setLineDash([4, 3]);
  ctx.beginPath();
  ctx.arc(cx, cy, minCircleR, 0, Math.PI * 2);
  ctx.stroke();
  ctx.setLineDash([]);

  // Crosshairs
  ctx.strokeStyle = 'rgba(255,255,255,0.08)';
  ctx.beginPath();
  ctx.moveTo(cx - maxR, cy); ctx.lineTo(cx + maxR, cy);
  ctx.moveTo(cx, cy - maxR); ctx.lineTo(cx, cy + maxR);
  ctx.stroke();

  // Rotated compass N indicator (heading-up)
  const rawHeading = Number(exo.PlayerHeadingDegrees);
  const headingRad = ((Number.isFinite(rawHeading) ? rawHeading : 0) * Math.PI) / 180;
  const nx = cx - Math.sin(headingRad) * (maxR - 2);
  const ny = cy - Math.cos(headingRad) * (maxR - 2);
  ctx.fillStyle = getComputedStyle(document.documentElement).getPropertyValue('--hud-accent') || '#FF7100';
  ctx.font = 'bold 9px Consolas, monospace';
  ctx.textAlign = 'center';
  ctx.textBaseline = 'middle';
  ctx.fillText('N', nx, ny);

  // Sample points & minimum genetic diversity circles
  for (let i = 0; i < points.length; i++) {
    const p = points[i];
    if (!p) continue;
    const rx = Number(p.RelativeX);
    const ry = Number(p.RelativeY);
    const dist = Number(p.DistanceMeters);
    const sx = cx + (Number.isFinite(rx) ? rx : 0) * pxPerM;
    const sy = cy - (Number.isFinite(ry) ? ry : 0) * pxPerM;
    const cleared = Number.isFinite(dist) && dist >= req;

    ctx.beginPath();
    ctx.arc(sx, sy, minCircleR, 0, Math.PI * 2);
    ctx.fillStyle = cleared ? 'rgba(66, 214, 116, 0.14)' : 'rgba(255, 76, 76, 0.18)';
    ctx.fill();
    ctx.strokeStyle = cleared ? '#42D674' : '#FF4C4C';
    ctx.lineWidth = 1.2;
    ctx.stroke();

    ctx.beginPath();
    ctx.arc(sx, sy, 3.5, 0, Math.PI * 2);
    ctx.fillStyle = cleared ? '#42D674' : '#FF4C4C';
    ctx.fill();

    const rawIdx = Number(p.Index);
    const idxLabel = `#${Number.isFinite(rawIdx) ? rawIdx : (i + 1)}`;
    ctx.fillStyle = '#E2E8F0';
    ctx.font = 'bold 9px Consolas, monospace';
    ctx.textAlign = 'left';
    ctx.textBaseline = 'bottom';
    ctx.fillText(idxLabel, sx + 5, sy - 4);
  }

  // Center player heading triangle (pointing UP)
  ctx.beginPath();
  ctx.moveTo(cx, cy - 6);
  ctx.lineTo(cx - 4.5, cy + 5);
  ctx.lineTo(cx + 4.5, cy + 5);
  ctx.closePath();
  ctx.fillStyle = '#FFFFFF';
  ctx.fill();
}

function toggleWebSystemMap() {
  const body = document.getElementById('webSystemMapBody');
  const btn = document.getElementById('btnWebToggleSystemMap');
  if (!body || !btn) return;
  const isNowHidden = !body.hidden;
  body.hidden = isNowHidden;
  btn.textContent = isNowHidden ? '🗺 2D SYSTEM MAP  ▾' : '🗺 2D SYSTEM MAP  ▴';
}
window.toggleWebSystemMap = toggleWebSystemMap;

function renderWebSystemMap(mapData) {
  const sec = document.getElementById('webSystemMapSection');
  const svg = document.getElementById('webSystemMapSvg');
  if (!sec || !svg) return;

  const nodes = mapData && Array.isArray(mapData.nodes) ? mapData.nodes : [];
  if (nodes.length === 0) {
    sec.hidden = true;
    lastWebSystemMapSig = '';
    return;
  }

  sec.hidden = false;
  const sig = `${mapData.width}x${mapData.height}|s${(mapData.spineLines || []).length}|b${(mapData.brackets || []).length}|m${(mapData.moonBrackets || []).length}|` +
    nodes.map(n => `${n.x},${n.y},${n.radiusPx}:${n.bodyName || ''}:${n.shortLabel || ''}:${n.bodyType || ''}:${n.starType || ''}:${n.fillHex}:${n.strokeHex}:${n.atmosphereHaloHex || ''}:${n.isStar ? 1 : 0}:${n.isRootStar ? 1 : 0}:${n.isBarycentre ? 1 : 0}:${n.isAsteroidBelt ? 1 : 0}:${n.isEarthLike ? 1 : 0}:${n.isHighGravity ? 1 : 0}:${n.hasRings ? 1 : 0}:${n.stationCount || 0}:${n.stationsSummary || ''}:${n.hasBioHalo ? 1 : 0}:${n.isSpanshOnly ? 1 : 0}:${n.parentIndex ?? -1}`).join('|');
  if (sig === lastWebSystemMapSig) return;
  lastWebSystemMapSig = sig;

  const ns = "http://www.w3.org/2000/svg";
  svg.setAttribute('width', String(mapData.width || 420));
  svg.setAttribute('height', String(mapData.height || 150));
  svg.replaceChildren();

  const makeEl = (tag, attrs) => {
    const el = document.createElementNS(ns, tag);
    for (const [k, v] of Object.entries(attrs)) el.setAttribute(k, String(v));
    return el;
  };

  const defs = makeEl('defs', {});
  svg.appendChild(defs);

  // 1. Left-hand orthogonal stellar barycentre tree bus
  const spineLines = Array.isArray(mapData.spineLines) ? mapData.spineLines : [];
  for (const sl of spineLines) {
    svg.appendChild(makeEl('line', {
      x1: sl.x1, y1: sl.y1, x2: sl.x2, y2: sl.y2,
      stroke: 'rgba(226,232,240,0.58)', 'stroke-width': 1.4
    }));
  }

  // 2. Connect main horizontal bodies per star/barycentre band,
  //    and primary moons edge-to-edge along each vertical moon column
  const lastHorizByBand = new Map();
  const lastMoonByParent = new Map();
  for (let i = 0; i < nodes.length; i++) {
    const n = nodes[i];
    const band = n.starBandIndex ?? 0;
    const indent = n.indentLevel ?? 0;
    if (n.isRootStar || n.isBarycentre) {
      lastHorizByBand.set(band, n);
    } else if (indent === 0) {
      const prev = lastHorizByBand.get(band);
      if (prev) {
        const prevPad = prev.isStar ? 4 : (prev.isAsteroidBelt ? -3 : 0);
        const curPad = n.isStar ? 4 : (n.isAsteroidBelt ? -3 : 0);
        svg.appendChild(makeEl('line', {
          x1: prev.x + prev.radiusPx + prevPad, y1: prev.y,
          x2: n.x - n.radiusPx - curPad, y2: n.y,
          stroke: 'rgba(255,255,255,0.22)', 'stroke-width': 1.2
        }));
      }
      lastHorizByBand.set(band, n);
      lastMoonByParent.set(i, n);
    } else if (n.parentIndex >= 0 && nodes[n.parentIndex]) {
      const p = nodes[n.parentIndex];
      if (Math.abs(n.x - p.x) < 1) {
        const prevInCol = lastMoonByParent.get(n.parentIndex) || p;
        svg.appendChild(makeEl('line', {
          x1: prevInCol.x, y1: prevInCol.y + prevInCol.radiusPx, x2: n.x, y2: n.y - n.radiusPx,
          stroke: 'rgba(255,255,255,0.22)', 'stroke-width': 1.1
        }));
        lastMoonByParent.set(n.parentIndex, n);
      } else if (Math.abs(n.y - p.y) < 1) {
        svg.appendChild(makeEl('line', {
          x1: p.x + p.radiusPx, y1: p.y, x2: n.x - n.radiusPx, y2: n.y,
          stroke: 'rgba(255,255,255,0.22)', 'stroke-width': 1.1
        }));
        lastMoonByParent.set(n.parentIndex, n);
      } else {
        const prevSub = lastMoonByParent.get(n.parentIndex) || p;
        svg.appendChild(makeEl('line', {
          x1: n.x, y1: prevSub.y + prevSub.radiusPx, x2: n.x, y2: n.y - n.radiusPx,
          stroke: 'rgba(255,255,255,0.22)', 'stroke-width': 1.1
        }));
        lastMoonByParent.set(n.parentIndex, n);
      }
    }
  }

  // 3. Binary pair top brackets
  const brackets = Array.isArray(mapData.brackets) ? mapData.brackets : [];
  for (const br of brackets) {
    svg.appendChild(makeEl('polyline', {
      points: `${br.x1},${br.anchorY1} ${br.x1},${br.topY} ${br.x2},${br.topY} ${br.x2},${br.anchorY2}`,
      fill: 'none', stroke: 'rgba(255, 195, 75, 0.72)', 'stroke-width': 1.3
    }));
  }

  // 3b. Binary moon left-side vertical brackets
  const moonBrackets = Array.isArray(mapData.moonBrackets) ? mapData.moonBrackets : [];
  for (const mb of moonBrackets) {
    svg.appendChild(makeEl('polyline', {
      points: `${mb.anchorX1},${mb.y1} ${mb.leftX},${mb.y1} ${mb.leftX},${mb.y2} ${mb.anchorX2},${mb.y2}`,
      fill: 'none', stroke: 'rgba(255, 195, 75, 0.72)', 'stroke-width': 1.25
    }));
  }

  // 4. Nodes (Barycentres ×, Asteroid Belts, Stars, Planets, Moons, Sub-moons, and Station badges)
  nodes.forEach((n, idx) => {
    const g = makeEl('g', { style: 'cursor:pointer;', opacity: n.isSpanshOnly ? '0.52' : '1' });

    if (n.isBarycentre) {
      const arm = 5.5;
      g.appendChild(makeEl('line', {
        x1: n.x - arm, y1: n.y - arm, x2: n.x + arm, y2: n.y + arm,
        stroke: '#F1F5F9', 'stroke-width': 1.8
      }));
      g.appendChild(makeEl('line', {
        x1: n.x - arm, y1: n.y + arm, x2: n.x + arm, y2: n.y - arm,
        stroke: '#F1F5F9', 'stroke-width': 1.8
      }));
      const tip = makeEl('title', {});
      tip.textContent = `${n.bodyName || n.shortLabel || 'Barycentre'}`;
      g.appendChild(tip);
      svg.appendChild(g);
      return;
    }

    if (n.isAsteroidBelt) {
      const rocks = [
        [-2.0, -13.0, 1.8, 0.6],
        [ 1.2,  -9.0, 2.3, 0.85],
        [-1.5,  -5.0, 1.9, 0.85],
        [ 2.2,  -1.5, 2.6, 0.9],
        [-1.0,   2.5, 2.2, 0.85],
        [ 1.8,   6.5, 2.4, 0.85],
        [-1.4,  10.0, 1.9, 0.65],
        [ 0.8,  13.2, 1.6, 0.55]
      ];
      for (const [dx, dy, r, op] of rocks) {
        g.appendChild(makeEl('circle', {
          cx: n.x + dx, cy: n.y + dy, r: r,
          fill: '#CBD5E1', opacity: String(op)
        }));
      }
      const tip = makeEl('title', {});
      tip.textContent = `${n.bodyName || n.shortLabel || 'Asteroid Belt'} (${n.bodyType || 'Asteroid Belt'})`;
      g.appendChild(tip);
      svg.appendChild(g);
      return;
    }

    let fillAttr = n.fillHex;
    if (n.isStar) {
      const glowId = `starGlow_${idx}`;
      const glowGrad = makeEl('radialGradient', { id: glowId });
      glowGrad.appendChild(makeEl('stop', { offset: '30%', 'stop-color': n.fillHex, 'stop-opacity': '0.65' }));
      glowGrad.appendChild(makeEl('stop', { offset: '70%', 'stop-color': n.fillHex, 'stop-opacity': '0.2' }));
      glowGrad.appendChild(makeEl('stop', { offset: '100%', 'stop-color': n.fillHex, 'stop-opacity': '0' }));
      defs.appendChild(glowGrad);
      g.appendChild(makeEl('circle', {
        cx: n.x, cy: n.y, r: n.radiusPx * 1.48,
        fill: `url(#${glowId})`
      }));

      if ((n.fillHex || '').toUpperCase() !== '#0B0E17') {
        const discId = `starDisc_${idx}`;
        const discGrad = makeEl('radialGradient', { id: discId, cx: '38%', cy: '38%', r: '62%' });
        const starTypeUpper = (n.starType || '').toUpperCase();
        const isBrownDwarf = starTypeUpper === 'L' || starTypeUpper === 'T' || starTypeUpper === 'Y';
        discGrad.appendChild(makeEl('stop', { offset: '0%', 'stop-color': isBrownDwarf ? '#D966A8' : '#FFFFFF' }));
        discGrad.appendChild(makeEl('stop', { offset: '55%', 'stop-color': n.fillHex }));
        discGrad.appendChild(makeEl('stop', { offset: '100%', 'stop-color': n.fillHex, 'stop-opacity': '0.78' }));
        defs.appendChild(discGrad);
        fillAttr = `url(#${discId})`;
      }
    } else if (n.isEarthLike) {
      const elwId = `elwDisc_${idx}`;
      const elwGrad = makeEl('linearGradient', { id: elwId, x1: '10%', y1: '10%', x2: '90%', y2: '90%' });
      elwGrad.appendChild(makeEl('stop', { offset: '0%', 'stop-color': '#EBF5FF' }));
      elwGrad.appendChild(makeEl('stop', { offset: '25%', 'stop-color': '#1E6BD6' }));
      elwGrad.appendChild(makeEl('stop', { offset: '58%', 'stop-color': '#388E3C' }));
      elwGrad.appendChild(makeEl('stop', { offset: '82%', 'stop-color': '#185AB4' }));
      elwGrad.appendChild(makeEl('stop', { offset: '100%', 'stop-color': '#786948' }));
      defs.appendChild(elwGrad);
      fillAttr = `url(#${elwId})`;
    }

    if (n.atmosphereHaloHex) {
      g.appendChild(makeEl('circle', {
        cx: n.x, cy: n.y, r: n.radiusPx + 3.2,
        fill: 'none', stroke: n.atmosphereHaloHex, 'stroke-width': 2.0, opacity: '0.55'
      }));
    }
    if (n.hasBioHalo) {
      g.appendChild(makeEl('circle', {
        cx: n.x, cy: n.y, r: n.radiusPx + 5.5,
        fill: 'none', stroke: '#42D674', 'stroke-width': 1.5, 'stroke-dasharray': '3 2'
      }));
    }
    g.appendChild(makeEl('circle', {
      cx: n.x, cy: n.y, r: n.radiusPx,
      fill: fillAttr, stroke: n.strokeHex, 'stroke-width': n.isStar ? 1 : (n.isHighGravity ? 2 : 1.2)
    }));
    if (n.hasRings) {
      g.appendChild(makeEl('ellipse', {
        cx: n.x, cy: n.y, rx: n.radiusPx * 1.68, ry: n.radiusPx * 0.48,
        fill: 'none', stroke: 'rgba(238,222,184,0.92)', 'stroke-width': n.isStar ? 2.6 : 2.1,
        transform: `rotate(-18 ${n.x} ${n.y})`
      }));
      g.appendChild(makeEl('ellipse', {
        cx: n.x, cy: n.y, rx: n.radiusPx * 1.34, ry: n.radiusPx * 0.36,
        fill: 'none', stroke: 'rgba(200,182,145,0.6)', 'stroke-width': 1.2,
        transform: `rotate(-18 ${n.x} ${n.y})`
      }));
    }
    if ((n.stationCount || 0) > 0) {
      const bx = n.x + n.radiusPx * 0.78 + 4.5;
      const by = n.y - n.radiusPx * 0.78 - 3.5;
      const hr = 5.4;
      const hexPts = [];
      for (let hi = 0; hi < 6; hi++) {
        const ang = (hi * 60 - 30) * Math.PI / 180.0;
        hexPts.push(`${(bx + hr * Math.cos(ang)).toFixed(1)},${(by + hr * Math.sin(ang)).toFixed(1)}`);
      }
      g.appendChild(makeEl('polygon', {
        points: hexPts.join(' '),
        fill: '#0F172A', stroke: '#FBBF24', 'stroke-width': 1.4
      }));
      g.appendChild(makeEl('circle', {
        cx: bx, cy: by, r: 1.8,
        fill: '#FEF08A'
      }));
    }

    const tip = makeEl('title', {});
    const stInfo = n.stationsSummary ? ` — ⬡ ${n.stationsSummary}` : '';
    tip.textContent = `${n.bodyName || n.shortLabel || ''} (${n.bodyType || ''})${stInfo}`;
    g.appendChild(tip);

    g.addEventListener('click', () => {
      const tbody = document.getElementById('explorationBodiesTableBody');
      if (!tbody) return;
      const rows = [...tbody.querySelectorAll('tr')].filter(r => r.children.length > 1);
      const targetFull = (n.bodyName || '').trim().toLowerCase();
      const targetShort = (n.shortLabel || '').trim().toLowerCase();
      const cleanCell = r => (r.children[0]?.textContent || '').replace(/^[└─\s]+/, '').trim().toLowerCase();
      const matchTr = (targetFull && rows.find(r => cleanCell(r) === targetFull))
        || (targetShort && rows.find(r => cleanCell(r) === targetShort))
        || (targetFull && rows.find(r => {
          const c = cleanCell(r);
          return c.endsWith(' ' + targetFull) || targetFull.endsWith(' ' + c);
        }));
      if (matchTr) {
        openWebRowDetailFromTr(matchTr);
      }
    });

    svg.appendChild(g);
  });
}

let lastWebRadioStationsSig = '';
let lastWebRadioPresetsSig = '';
let webRadioIsPlaying = false;

function renderWebCockpitRadio(status, stations, presets, opts, fl) {
  const sel = document.getElementById('webRadioStation');
  const btn = document.getElementById('btnWebRadioToggle');
  const vol = document.getElementById('webRadioVolume');
  const stEl = document.getElementById('webRadioStatus');
  const freqEl = document.getElementById('webRadioFreq');
  const sigEl = document.getElementById('webRadioSignalBadge');
  const npEl = document.getElementById('webRadioNowPlaying');
  const favBtn = document.getElementById('btnWebRadioFavorite');
  const dspSel = document.getElementById('webRadioDspMode');
  const presetsHost = document.getElementById('webRadioPresets');
  const t = (k, fb) => (fl && fl[k]) ? fl[k] : fb;

  if (sel && Array.isArray(stations) && stations.length > 0) {
    const sig = stations.map(x => `${x.Id}:${x.Name}`).join('|');
    if (sig !== lastWebRadioStationsSig) {
      lastWebRadioStationsSig = sig;
      sel.replaceChildren();
      stations.forEach((x, i) => {
        const opt = document.createElement('option');
        opt.value = x.Id;
        opt.textContent = `${(101.4 + i * 3.4).toFixed(1)} MHz · ${x.Name}`;
        sel.appendChild(opt);
      });
    }
  }

  if (presetsHost && Array.isArray(presets)) {
    const curId = (status && status.StationId) || '';
    const pSig = `${curId}|` + presets.map(x => `${x.Id}:${x.Name}`).join('|');
    if (pSig !== lastWebRadioPresetsSig) {
      lastWebRadioPresetsSig = pSig;
      presetsHost.innerHTML = presets.map((st, idx) => {
        const active = st.Id && curId && st.Id.toLowerCase() === curId.toLowerCase();
        const rawName = String(st.Name || st.Id || '');
        const label = rawName.length > 18 ? `${rawName.slice(0, 17)}…` : rawName;
        const borderStyle = active ? 'border-color:var(--hud-accent);color:var(--hud-accent);' : '';
        return `<button type="button" class="deck-button" style="min-height:38px;padding:4px 10px;font-size:0.78rem;${borderStyle}" data-station-id="${escapeHtml(st.Id)}" onclick="playWebRadioPreset(this.dataset.stationId)">CH ${idx + 1} · ${escapeHtml(label)}</button>`;
      }).join('');
    }
  }

  if (opts) {
    const ad = document.getElementById('webRadioAutoDuck');
    const sq = document.getElementById('webRadioSquelch');
    const cd = document.getElementById('webRadioCombatDuck');
    const ws = document.getElementById('webRadioWitchspaceStatic');
    if (ad) ad.checked = !!opts.autoDuck;
    if (sq) sq.checked = !!opts.squelch;
    if (cd) cd.checked = !!opts.combatDuck;
    if (ws) ws.checked = !!opts.witchspaceStatic;
  }

  if (status) {
    webRadioIsPlaying = !!status.IsPlaying;
    if (sel && status.StationId && document.activeElement !== sel) sel.value = status.StationId;
    if (btn) btn.textContent = webRadioIsPlaying ? '■ Stop' : '▶ Play';
    if (favBtn) favBtn.textContent = status.IsFavorite ? '★' : '☆';
    if (vol && document.activeElement !== vol) vol.value = String(status.VolumePercent ?? 45);
    const volVal = document.getElementById('webRadioVolumeVal');
    if (volVal) volVal.textContent = `${status.VolumePercent ?? 45} %`;
    if (dspSel && status.DspMode && document.activeElement !== dspSel) dspSel.value = status.DspMode;
    if (freqEl && status.FrequencyMhz) freqEl.textContent = `${status.FrequencyMhz} MHz`;
    if (sigEl) {
      const sState = status.SignalState || 'standby';
      const sigMap = {
        locked: [`● ${t('radioSignalLocked', 'SIGNAL LOCK')}`, 'var(--hud-ok)'],
        connecting: [`◌ ${t('radioSignalConnecting', 'TUNING...')}`, 'var(--hud-secondary)'],
        reconnecting: [`◌ ${t('radioSignalReconnecting', 'RECONNECTING')}`, 'var(--hud-secondary)'],
        error: [`▲ ${t('radioSignalError', 'NO CARRIER')}`, 'var(--hud-danger)'],
        standby: [`● ${t('radioSignalStandby', 'STANDBY')}`, 'var(--hud-muted)']
      };
      const [sigText, sigCol] = sigMap[sState] || sigMap.standby;
      sigEl.textContent = sigText;
      sigEl.style.color = sigCol;
      sigEl.style.borderColor = sigCol;
    }
    if (npEl) {
      npEl.textContent = status.NowPlaying
        ? `♪ ${status.NowPlaying}`
        : (status.IsPlaying ? `♪ ${status.StationName} · ${t('radioNowPlayingNone', 'Awaiting ICY transmission metadata...')}` : `♪ ${t('radioNowPlayingNone', 'Awaiting ICY transmission metadata...')}`);
    }
    const sleepSel = document.getElementById('webRadioSleepTimer');
    if (sleepSel && document.activeElement !== sleepSel) {
      const mins = Number(status.SleepTimerRemainingMinutes || 0);
      if (mins <= 0) sleepSel.value = '0';
      else {
        const matchOpt = [...sleepSel.options].find(o => Number(o.value) >= mins && Number(o.value) > 0);
        if (matchOpt) sleepSel.value = matchOpt.value;
      }
    }
    const sleepSuffix = status.SleepTimerRemainingMinutes > 0 ? ` · ⏱ ${status.SleepTimerRemainingMinutes} min` : '';
    if (stEl) stEl.textContent = (status.IsDucked ? `${status.StatusMessage} (Ducked)` : (status.StatusMessage || 'Standby')) + sleepSuffix;
  }
}

function applyWebLiveSpectrum(boxId, barsId, bands) {
  const box = document.getElementById(boxId);
  const barsHost = document.getElementById(barsId);
  if (!box || !barsHost) return;
  if (barsHost.children.length !== bands.length)
    ensureWebVizBars(barsId, bands.length);
  box.classList.add('live-fft');
  const count = Math.min(barsHost.children.length, bands.length);
  for (let i = 0; i < count; i++) {
    const pct = Math.max(0, Math.min(100, Number(bands[i]) || 0));
    const px = Math.round(4 + 28 * (pct / 100));
    barsHost.children[i].style.height = `${px}px`;
  }
}

let webAudioMixerState = {};
let webLocalAudioCtx = null;
let webLocalSfxEnabled = safeStorageGet('hudnopy_web_local_sfx') === '1';
let webLocalRadioMirror = safeStorageGet('hudnopy_web_local_radio') === '1';
let webLocalRadioCurrentUrl = '';

function playWebLocalClickSfx() {
  if (!webLocalSfxEnabled) return;
  try {
    const Ctx = window.AudioContext || window.webkitAudioContext;
    if (!Ctx) return;
    if (!webLocalAudioCtx) webLocalAudioCtx = new Ctx();
    if (webLocalAudioCtx.state === 'suspended') webLocalAudioCtx.resume();
    const now = webLocalAudioCtx.currentTime;
    const osc = webLocalAudioCtx.createOscillator();
    const gain = webLocalAudioCtx.createGain();
    osc.type = 'sine';
    osc.frequency.setValueAtTime(1820, now);
    osc.frequency.exponentialRampToValueAtTime(880, now + 0.028);
    gain.gain.setValueAtTime(0.08, now);
    gain.gain.exponentialRampToValueAtTime(0.001, now + 0.032);
    osc.connect(gain);
    gain.connect(webLocalAudioCtx.destination);
    osc.start(now);
    osc.stop(now + 0.035);
  } catch { }
}

function toggleWebLocalSfx(enabled) {
  webLocalSfxEnabled = !!enabled;
  safeStorageSet('hudnopy_web_local_sfx', webLocalSfxEnabled ? '1' : '0');
  if (webLocalSfxEnabled) playWebLocalClickSfx();
}
window.toggleWebLocalSfx = toggleWebLocalSfx;

function toggleWebLocalRadioMirror(enabled) {
  webLocalRadioMirror = !!enabled;
  safeStorageSet('hudnopy_web_local_radio', webLocalRadioMirror ? '1' : '0');
  syncWebLocalRadioMirror(lastPayload && lastPayload.radioStatus, lastPayload && lastPayload.radioStations);
}
window.toggleWebLocalRadioMirror = toggleWebLocalRadioMirror;

function syncWebLocalRadioMirror(status, stations) {
  const audioEl = document.getElementById('webLocalRadioAudio');
  if (!audioEl) return;
  const st = (webLocalRadioMirror && status && status.IsPlaying && Array.isArray(stations))
    ? stations.find(x => x.Id === status.StationId)
    : null;
  const url = st && st.StreamUrl ? safeHttpsUrl(st.StreamUrl) : null;
  if (!url) {
    if (!audioEl.paused) audioEl.pause();
    if (audioEl.src) { audioEl.removeAttribute('src'); audioEl.load(); }
    webLocalRadioCurrentUrl = '';
    return;
  }
  const rawVol = status.VolumePercent ?? 45;
  const parsedVol = Number.isFinite(Number(rawVol)) ? Number(rawVol) : 45;
  const isMuted = !!(webAudioMixerState && (webAudioMixerState.radioMuted || webAudioMixerState.masterMuted));
  const vol = isMuted ? 0 : Math.max(0, Math.min(1, parsedVol / 100));
  audioEl.volume = status.IsDucked ? vol * 0.25 : vol;
  if (webLocalRadioCurrentUrl !== url) {
    webLocalRadioCurrentUrl = url;
    audioEl.src = url;
    audioEl.play().catch(() => { });
  } else if (audioEl.paused) {
    audioEl.play().catch(() => { });
  }
}

function renderWebAudioMixer(mixer, radioStatus, radioStations) {
  const sfxCb = document.getElementById('webLocalSfxToggle');
  const radCb = document.getElementById('webLocalRadioToggle');
  if (sfxCb) sfxCb.checked = webLocalSfxEnabled;
  if (radCb) radCb.checked = webLocalRadioMirror;
  if (mixer) webAudioMixerState = mixer;
  syncWebLocalRadioMirror(radioStatus, radioStations);
  if (!mixer) return;
  const applyMuteSlider = (sliderId, minusId, plusId, valId, muteBtnId, savedVal, muted) => {
    const s = document.getElementById(sliderId);
    const m = document.getElementById(minusId);
    const p = document.getElementById(plusId);
    const v = document.getElementById(valId);
    const b = document.getElementById(muteBtnId);
    if (b) {
      b.textContent = muted ? '🔇' : '🔊';
      b.classList.toggle('muted-active', !!muted);
    }
    if (s) {
      s.disabled = !!muted;
      if (document.activeElement !== s) s.value = muted ? '0' : String(savedVal);
    }
    if (m) m.disabled = !!muted;
    if (p) p.disabled = !!muted;
    if (v) {
      v.textContent = muted ? '0 %' : `${savedVal} %`;
      v.style.opacity = muted ? '0.45' : '1';
      v.style.color = muted ? 'var(--hud-muted)' : 'var(--hud-accent)';
    }
  };
  applyMuteSlider('webRadioVolume', 'btnWebRadioVolMinus', 'btnWebRadioVolPlus', 'webRadioVolumeVal', 'btnWebMuteRadio', mixer.radioVolume ?? 45, !!mixer.radioMuted);
}

async function setWebAudioMixer(patch) {
  playWebLocalClickSfx();
  try {
    await fetch('/api/audio/mixer', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify(patch)
    });
  } catch { }
}
window.setWebAudioMixer = setWebAudioMixer;

function stepWebSlider(id, delta, onApply) {
  const el = document.getElementById(id);
  if (!el) return;
  const min = Number(el.min || 0);
  const max = Number(el.max || 100);
  const next = Math.max(min, Math.min(max, (Number(el.value) || 0) + delta));
  el.value = String(next);
  const valEl = document.getElementById(`${id}Val`);
  if (valEl) valEl.textContent = `${next} %`;
  if (typeof onApply === 'function') onApply(next);
}
window.stepWebSlider = stepWebSlider;

async function toggleWebAudioMute(channel) {
  const key = `${channel}Muted`;
  await setWebAudioMixer({ [key]: !webAudioMixerState[key] });
}
window.toggleWebAudioMute = toggleWebAudioMute;

async function stepWebRadioStation(dir) {
  try {
    await fetch('/api/radio', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ action: dir === 'prev' ? 'prev' : 'next' })
    });
  } catch { }
}
window.stepWebRadioStation = stepWebRadioStation;

async function playWebRadioPreset(stationId) {
  try {
    await fetch('/api/radio', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ action: 'play', stationId })
    });
  } catch { }
}
window.playWebRadioPreset = playWebRadioPreset;

async function toggleWebRadioFavorite() {
  const sel = document.getElementById('webRadioStation');
  try {
    await fetch('/api/radio', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ action: 'favorite', stationId: sel ? sel.value : '' })
    });
  } catch { }
}
window.toggleWebRadioFavorite = toggleWebRadioFavorite;

async function setWebRadioDsp(mode) {
  try {
    await fetch('/api/radio', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ action: 'dsp', dspMode: mode })
    });
  } catch { }
}
window.setWebRadioDsp = setWebRadioDsp;

async function setWebRadioSleep(mins) {
  try {
    await fetch('/api/radio', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ action: 'sleep', sleepMinutes: Number(mins) || 0 })
    });
  } catch { }
}
window.setWebRadioSleep = setWebRadioSleep;

async function updateWebRadioOptions() {
  const ad = document.getElementById('webRadioAutoDuck');
  const sq = document.getElementById('webRadioSquelch');
  const cd = document.getElementById('webRadioCombatDuck');
  const ws = document.getElementById('webRadioWitchspaceStatic');
  try {
    await fetch('/api/radio', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({
        action: 'options',
        autoDuck: ad ? ad.checked : true,
        squelch: sq ? sq.checked : true,
        combatDuck: cd ? cd.checked : true,
        witchspaceStatic: ws ? ws.checked : true
      })
    });
  } catch { }
}
window.updateWebRadioOptions = updateWebRadioOptions;

async function toggleWebRadio() {
  const sel = document.getElementById('webRadioStation');
  const stationId = sel ? sel.value : '';
  try {
    await fetch('/api/radio', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ action: webRadioIsPlaying ? 'stop' : 'play', stationId })
    });
  } catch { }
}
window.toggleWebRadio = toggleWebRadio;

async function changeWebRadioStation() {
  if (!webRadioIsPlaying) return;
  const sel = document.getElementById('webRadioStation');
  if (!sel) return;
  try {
    await fetch('/api/radio', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ action: 'play', stationId: sel.value })
    });
  } catch { }
}
window.changeWebRadioStation = changeWebRadioStation;

async function setWebRadioVolume(val) {
  try {
    await fetch('/api/radio', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ action: 'volume', volume: Number(val) })
    });
  } catch { }
}
window.setWebRadioVolume = setWebRadioVolume;

// Do not auto-register Service Worker on self-signed HTTPS localhost certs,
// as Chromium rejects SW registration with SSL certificate warnings on every load.
// PWA installability is still provided via /manifest.json and /icon.svg.
if ('serviceWorker' in navigator && navigator.serviceWorker.getRegistrations) {
  navigator.serviceWorker.getRegistrations()
    .then(regs => regs.forEach(r => r.unregister().catch(() => { })))
    .catch(() => { });
}

initWebInputConstraints();
updateSectionTabs();

// Integrated Touchscreen Table Row Detail HUD Popup
let currentWebRowDetailText = '';
let currentWebRowDetailTr = null;

function getNavigableWebTableRows(table) {
  if (!table) return [];
  return [...table.querySelectorAll('tbody tr')].filter(r => {
    const c = r.children;
    return c.length > 0 && !(c.length === 1 && c[0].hasAttribute('colspan'));
  });
}

function openWebRowDetailFromTr(tr) {
  const table = tr.closest('table.hud-table');
  if (!table) return;
  const cells = [...tr.children];
  if (!cells.length) return;
  if (cells.length === 1 && cells[0].hasAttribute('colspan')) return;

  currentWebRowDetailTr = tr;
  currentWebRowDetailTbodyId = tr.parentElement?.id || '';
  const rows = getNavigableWebTableRows(table);
  const rowIndex = Math.max(0, rows.indexOf(tr));
  currentWebRowDetailRowIndex = rowIndex;
  const counterEl = document.getElementById('webRowDetailCounter');
  const prevBtn = document.getElementById('btnWebPrevRowDetail');
  const nextBtn = document.getElementById('btnWebNextRowDetail');
  if (counterEl) { counterEl.hidden = false; counterEl.textContent = `${rowIndex + 1} / ${Math.max(1, rows.length)}`; }
  if (prevBtn) { prevBtn.hidden = false; prevBtn.disabled = rowIndex <= 0; }
  if (nextBtn) { nextBtn.hidden = false; nextBtn.disabled = rowIndex + 1 >= rows.length; }

  const headers = [...table.querySelectorAll('thead th')].map(th => (th.textContent || '').trim());
  const fields = [];
  for (let i = 0; i < cells.length; i++) {
    const label = headers[i] || `#${i + 1}`;
    const td = cells[i];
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
  const opTr = operationsTranslations || {};
  let routeSystemNameToEnrich = '';
  let routeSystemNameForCopy = '';
  let routeBaseFieldsSnapshot = null;
  let routeBaseSources = ['NavRoute.json'];
  if (tbodyId === 'routeTableBody' && fields.length > 1) {
    routeSystemNameToEnrich = (fields[1].value || '').trim();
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
    const cachedIntel = window.__routeSystemIntelCache && window.__routeSystemIntelCache[sysNameLower];
    if (cachedIntel) {
      (Array.isArray(cachedIntel.fields) ? cachedIntel.fields : []).forEach(f => fields.push(f));
      const allSrc = [...new Set([...routeBaseSources, ...(Array.isArray(cachedIntel.sources) ? cachedIntel.sources : [])])];
      fields.push({ label: opTr.routeIntelSource || 'Source', value: allSrc.join(' + ') });
      routeSystemNameToEnrich = '';
    } else {
      fields.push({ label: opTr.routeIntelSection || 'External Intel', value: opTr.routeIntelLoading || 'Querying EDSM / Spansh...' });
      fields.push({ label: opTr.routeIntelSource || 'Source', value: routeBaseSources.join(' + ') });
    }
  }

  const ardentBtn = document.getElementById('btnWebRowDetailArdent');
  window.__webRowDetailArdentCommodity = '';
  if (ardentBtn) {
    const ardentEnabled = !!(lastPayload && lastPayload.enabledIntegrations && lastPayload.enabledIntegrations.ardentMarketApi);
    if ((tbodyId === 'marketTableBody' || tbodyId === 'cargoTableBody') && ardentEnabled && fields[0] && fields[0].value && fields[0].value !== '—') {
      window.__webRowDetailArdentCommodity = fields[0].value;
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
  const dp = (lastPayload && lastPayload.detailPopup) || {};
  const rowContextActions = [];
  const detailTbodyId = tr.parentElement?.id || '';
  const stateObj = (lastPayload && lastPayload.state) || {};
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
      if (body.BodyName) rowContextActions.push({ label: `📋 ${body.BodyName}`, onClick: () => copyWebQuickText(body.BodyName) });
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
      if (m.DestinationSystem) rowContextActions.push({ label: `📋 ${m.DestinationSystem}`, onClick: () => copyWebQuickText(m.DestinationSystem) });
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
      if (matName) rowContextActions.push({ label: `📋 ${matName}`, onClick: () => copyWebQuickText(matName) });
    }
  } else if (detailTbodyId === 'engineersTableBody' && fields[0]?.value && fields[0].value !== '—') {
    const engName = fields[0].value;
    rowContextActions.push({ label: `📋 ${engName}`, onClick: () => copyWebQuickText(engName) });
  } else if (detailTbodyId === 'webStoredShipsTableBody' && Array.isArray(stateObj.StoredShips)) {
    const sh = stateObj.StoredShips[rowIndex];
    if (sh && sh.StarSystem) rowContextActions.push({ label: `📋 ${sh.StarSystem}`, onClick: () => copyWebQuickText(sh.StarSystem) });
  } else if (detailTbodyId === 'webStoredModulesTableBody' && Array.isArray(stateObj.StoredModules)) {
    const sm = stateObj.StoredModules[rowIndex];
    if (sm && sm.StarSystem) rowContextActions.push({ label: `📋 ${sm.StarSystem}`, onClick: () => copyWebQuickText(sm.StarSystem) });
  } else if (detailTbodyId === 'webCommunityGoalsTableBody' && Array.isArray(stateObj.CommunityGoals)) {
    const cg = stateObj.CommunityGoals[rowIndex];
    if (cg && cg.StarSystem) rowContextActions.push({ label: `📋 ${cg.StarSystem}`, onClick: () => copyWebQuickText(cg.StarSystem) });
  } else if (detailTbodyId === 'spanshStationsTableBody' && fields[0]?.value && fields[0].value !== '—') {
    const stName = fields[0].value;
    rowContextActions.push({ label: `📋 ${stName}`, onClick: () => copyWebQuickText(stName) });
  } else if (detailTbodyId === 'webGalnetTableBody') {
    const articles = (lastPayload && Array.isArray(lastPayload.galnetArticles)) ? lastPayload.galnetArticles : [];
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
              u.lang = sectionLanguage || 'en-GB';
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
            u.lang = sectionLanguage || 'en-GB';
            window.speechSynthesis.speak(u);
          } catch { }
        }
      });
    }
  }

  fieldsEl.innerHTML = fields.map(f => {
    const wide = f.value.length > 48 || f.value.includes('\n') ? ' wide' : '';
    return `<div class="row-detail-field${wide}">` +
      `<div class="row-detail-field-label">${escapeHtml(f.label)}</div>` +
      `<div class="row-detail-field-value">${escapeHtml(f.value)}</div>` +
      `</div>`;
  }).join('');

  currentWebRowDetailText = `${category}: ${title}\n` + fields.map(f => `${f.label}: ${f.value}`).join('\n');
  if (routeSystemNameForCopy) {
    const sysCopy = routeSystemNameForCopy;
    rowContextActions.push({ label: `📋 ${sysCopy}`, onClick: () => copyWebQuickText(sysCopy) });
  }
  const covasBox = document.getElementById('webRowDetailCovasBox');
  if (covasBox) covasBox.hidden = true;
  currentWebRowDetailCovasPrompt = buildWebCovasDetailPrompt(resolveWebCovasKind(detailTbodyId, category), category, title, fields);
  renderWebRowDetailContextActions(rowContextActions);
  overlay.hidden = false;

  if (routeSystemNameToEnrich && routeBaseFieldsSnapshot) {
    const targetTr = tr;
    const targetKey = routeSystemNameToEnrich.toLowerCase();
    fetch(`/api/route/system-intel?system=${encodeURIComponent(routeSystemNameToEnrich)}`)
      .then(r => r.ok ? r.json() : null)
      .then(data => {
        if (!data || !data.success) return;
        window.__routeSystemIntelCache = window.__routeSystemIntelCache || {};
        window.__routeSystemIntelCache[targetKey] = data;
        if (currentWebRowDetailTr !== targetTr || overlay.hidden) return;
        const merged = [...routeBaseFieldsSnapshot, ...(Array.isArray(data.fields) ? data.fields : [])];
        const allSrc = [...new Set([...routeBaseSources, ...(Array.isArray(data.sources) ? data.sources : [])])];
        merged.push({ label: opTr.routeIntelSource || 'Source', value: allSrc.join(' + ') });
        fieldsEl.innerHTML = merged.map(f => {
          const wide = String(f.value || '').length > 48 || String(f.value || '').includes('\n') ? ' wide' : '';
          return `<div class="row-detail-field${wide}">` +
            `<div class="row-detail-field-label">${escapeHtml(f.label)}</div>` +
            `<div class="row-detail-field-value">${escapeHtml(f.value)}</div>` +
            `</div>`;
        }).join('');
        currentWebRowDetailText = `${category}: ${title}\n` + merged.map(f => `${f.label}: ${f.value}`).join('\n');
      })
      .catch(() => { });
  }
}

let currentWebRowDetailCovasPrompt = '';
let currentWebRowDetailCovasBtn = null;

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
  const dp = (lastPayload && lastPayload.detailPopup) || {};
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
  return (templates[kind] || templates.generic).replace('{0}', summary);
}

function canShowWebRowDetailCovas() {
  return !!(lastPayload && lastPayload.aiCopilotEnabled)
    && !webAiHandsFreeActive
    && !(lastPayload && lastPayload.aiHandsFreeActive)
    && !!currentWebRowDetailCovasPrompt;
}

function refreshWebRowDetailCovasButtonState() {
  if (!currentWebRowDetailCovasBtn) return;
  const dp = (lastPayload && lastPayload.detailPopup) || {};
  if (!canShowWebRowDetailCovas()) {
    currentWebRowDetailCovasBtn.hidden = true;
    return;
  }
  currentWebRowDetailCovasBtn.hidden = false;
  currentWebRowDetailCovasBtn.disabled = webAiBusy;
  currentWebRowDetailCovasBtn.textContent = webAiBusy
    ? `⏳ ${dp.covasThinking || 'COVAS is thinking...'}`
    : `🤖 ${dp.askCovas || 'Ask COVAS'}`;
}

let rowDetailCovasSeq = 0;

async function askWebCovasFromRowDetail() {
  if (webAiBusy || !currentWebRowDetailCovasPrompt || !canShowWebRowDetailCovas()) return;
  const prompt = currentWebRowDetailCovasPrompt;
  const mySeq = ++rowDetailCovasSeq;
  const targetTr = currentWebRowDetailTr;
  const targetDashIdx = currentWebDashboardCardIndex;
  const overlay = document.getElementById('webRowDetailOverlay');
  const dp = (lastPayload && lastPayload.detailPopup) || {};
  const box = document.getElementById('webRowDetailCovasBox');
  const replyEl = document.getElementById('webRowDetailCovasReply');
  const openBtn = document.getElementById('btnWebOpenRowDetailInCovas');
  if (box) box.hidden = false;
  if (replyEl) replyEl.textContent = `⏳ ${dp.covasThinking || 'COVAS is thinking...'}`;
  if (openBtn) openBtn.textContent = `💬 ${dp.openInCovas || 'Open in COVAS'}`;

  const appendLog = (who, msg) => appendWebAiChatBubble(who, msg);
  appendLog('CMDR', prompt);

  webAiBusy = true;
  refreshWebRowDetailCovasButtonState();
  const sendBtn = document.getElementById('btnWebAiSend');
  if (sendBtn) sendBtn.disabled = true;
  try {
    const data = await postWebJson('/api/ai/ask', { prompt });
    const reply = data.reply || '---';
    appendLog('COVAS', reply);
    const sameTarget = mySeq === rowDetailCovasSeq && currentWebRowDetailTr === targetTr && currentWebDashboardCardIndex === targetDashIdx && overlay && !overlay.hidden;
    if (replyEl && sameTarget) replyEl.textContent = reply;
  } catch (err) {
    const errText = `⚠ ${String(err)}`;
    appendLog('COVAS', errText);
    const sameTarget = mySeq === rowDetailCovasSeq && currentWebRowDetailTr === targetTr && currentWebDashboardCardIndex === targetDashIdx && overlay && !overlay.hidden;
    if (replyEl && sameTarget) replyEl.textContent = errText;
  } finally {
    webAiBusy = false;
    if (sendBtn) sendBtn.disabled = false;
    refreshWebRowDetailCovasButtonState();
  }
}

function openWebRowDetailInCovas() {
  closeWebRowDetail();
  const actBtn = document.querySelector('nav.tabs button[onclick*="\'activity\'"]');
  if (actBtn) actBtn.click();
  const input = document.getElementById('webAiPrompt');
  if (input && typeof input.focus === 'function') input.focus();
}
window.openWebRowDetailInCovas = openWebRowDetailInCovas;

function renderWebRowDetailContextActions(actions) {
  const wrap = document.getElementById('webRowDetailContextActions');
  if (!wrap) return;
  wrap.replaceChildren();
  currentWebRowDetailCovasBtn = null;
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
    currentWebRowDetailCovasBtn = covasBtn;
    wrap.append(covasBtn);
    refreshWebRowDetailCovasButtonState();
  }
  wrap.hidden = wrap.children.length === 0;
}

function copyWebQuickText(text) {
  if (!text) return;
  if (navigator.clipboard && navigator.clipboard.writeText) {
    navigator.clipboard.writeText(text).then(() => showToast(`✓ 📋 ${text}`)).catch(() => { });
  }
}

function openWebStandaloneDetail(category, title, fields, actions) {
  currentWebRowDetailTr = null;
  currentWebDashboardCardIndex = -1;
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
  fieldsEl.innerHTML = fields.map(f => {
    const val = String(f.value ?? '—');
    const wide = val.length > 48 || val.includes('\n') ? ' wide' : '';
    return `<div class="row-detail-field${wide}">` +
      `<div class="row-detail-field-label">${escapeHtml(f.label)}</div>` +
      `<div class="row-detail-field-value">${escapeHtml(val)}</div>` +
      `</div>`;
  }).join('');
  currentWebRowDetailText = `${category}: ${title}\n` + fields.map(f => `${f.label}: ${f.value}`).join('\n');
  const covasBox = document.getElementById('webRowDetailCovasBox');
  if (covasBox) covasBox.hidden = true;
  currentWebRowDetailCovasPrompt = buildWebCovasDetailPrompt(resolveWebCovasKind('', category), category, title, fields);
  renderWebRowDetailContextActions(actions || []);
  overlay.hidden = false;
}

function openWebHeaderModuleDetail(module) {
  const dp = (lastPayload && lastPayload.detailPopup) || {};
  const s = (lastPayload && lastPayload.state) || {};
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
      if (s.CurrentSystem && s.CurrentSystem !== '---') {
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
      if (dest) actions.push({ label: `📋 ${dest}`, onClick: () => copyWebQuickText(dest) });
      break;
    }
    case 'hullShield': {
      const mods = Array.isArray(s.ShipModules) ? s.ShipModules : [];
      const damaged = mods.filter(m => typeof m.HealthPercent === 'number' && m.HealthPercent < 99.5)
        .sort((a, b) => a.HealthPercent - b.HealthPercent).slice(0, 6)
        .map(m => `${m.DisplayName}: ${Math.round(m.HealthPercent)}%`);
      title = `${s.ShipName || ''} (${s.ShipType || ''})`.trim() || title;
      fields.push({ label: dp.hull || 'Hull', value: `${Math.round(Number(s.HullHealth) || 0)}%` });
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
        .map(c => `${c.Name}: ${c.Count} t`);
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
      const totalUnsold = (Number(s.UnsoldCartographyCredits) || 0) + (Number(s.UnsoldExobiologyCredits) || 0);
      title = `${formatNumber(totalUnsold)} CR`;
      fields.push({ label: dp.unsoldCarto || 'Unsold cartography', value: `${formatNumber(s.UnsoldCartographyCredits || 0)} CR` });
      fields.push({ label: dp.unsoldExo || 'Unsold exobiology', value: `${formatNumber(s.UnsoldExobiologyCredits || 0)} CR` });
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

const WEB_DASHBOARD_CARD_IDS = ['commander', 'location', 'vitals', 'session', 'alerts', 'route', 'activity'];
let currentWebDashboardCardIndex = -1;

function openWebDashboardCardDetail(index) {
  const payload = lastPayload;
  if (!payload || !payload.state) return;
  const clamped = Math.max(0, Math.min(WEB_DASHBOARD_CARD_IDS.length - 1, index));
  const cardId = WEB_DASHBOARD_CARD_IDS[clamped];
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
      fields.push({ label: 'CR', value: `${formatNumber(s.Credits || 0)} CR` });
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
      if (title !== '—') {
        actions.push({ label: `📋 ${title}`, onClick: () => copyWebQuickText(title) });
        actions.push({ label: '🌐 Inara', onClick: () => window.open(`https://inara.cz/elite/starsystem/?search=${encodeURIComponent(title)}`, '_blank', 'noopener,noreferrer') });
      }
      break;
    }
    case 'vitals': {
      category = (fl.resources || 'SHIP VITALS').toUpperCase();
      title = `${s.ShipName || '---'} (${s.ShipType || '---'})`;
      const fuelPct = s.FuelMax > 0 ? ((s.FuelMain / s.FuelMax) * 100) : 0;
      fields.push({ label: dp.hull || 'Hull', value: `${Math.round(Number(s.HullHealth) || 0)}%` });
      fields.push({ label: dp.shields || 'Shields', value: s.ShieldsUp ? (dp.shieldsUp || 'Active') : (dp.shieldsDown || 'Down') });
      fields.push({ label: dp.mainTank || 'Main tank', value: `${Number(s.FuelMain || 0).toFixed(2)} / ${Number(s.FuelMax || 0).toFixed(2)} t (${fuelPct.toFixed(1)}%)` });
      fields.push({ label: dp.reservoir || 'Reservoir', value: `${Number(s.FuelReservoir || 0).toFixed(2)} t` });
      fields.push({ label: dp.occupancy || 'Cargo', value: `${s.CargoUsed || 0} / ${s.CargoCapacity || 0} t` });
      fields.push({ label: 'PIPS', value: `SYS ${s.PipsSys ?? 0} · ENG ${s.PipsEng ?? 0} · WEP ${s.PipsWep ?? 0}` });
      fields.push({ label: dp.hardpoints || 'Hardpoints', value: s.HardpointsDeployed ? (dp.yes || 'Yes') : (dp.no || 'No') });
      fields.push({ label: dp.overheating || 'Overheating', value: s.OverHeating ? (dp.yes || 'Yes') : (dp.no || 'No') });
      const damaged = (Array.isArray(s.ShipModules) ? s.ShipModules : [])
        .filter(m => (Number(m.HealthPercent) || 100) < 99.5)
        .sort((a, b) => (a.HealthPercent || 0) - (b.HealthPercent || 0))
        .slice(0, 6)
        .map(m => `${m.DisplayName}: ${Math.round(m.HealthPercent || 0)}%`);
      fields.push({ label: dp.damagedModules || 'Damaged modules', value: damaged.length ? damaged.join('\n') : (dp.allModulesOk || 'All at 100%') });
      break;
    }
    case 'session': {
      category = (dash.sessionStatsTitle || 'SESSION SUMMARY').toUpperCase();
      const net = Number(s.SessionStats?.NetCredits) || 0;
      title = `${net >= 0 ? '+' : ''}${formatNumber(net)} CR`;
      const sumEl = document.getElementById('webSessionStatsSummary');
      const galEl = document.getElementById('webGalaxyStatusLine');
      fields.push({ label: dp.summary || 'Summary', value: sumEl?.textContent || '—' });
      fields.push({ label: dp.unsoldCarto || 'Unsold cartography', value: `${formatNumber(s.UnsoldCartographyCredits || 0)} CR` });
      fields.push({ label: dp.unsoldExo || 'Unsold exobiology', value: `${formatNumber(s.UnsoldExobiologyCredits || 0)} CR` });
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
      const copyTarget = s.JumpTargetSystem || (title !== '—' ? title : '');
      if (copyTarget) actions.push({ label: `📋 ${copyTarget}`, onClick: () => copyWebQuickText(copyTarget) });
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
  currentWebDashboardCardIndex = clamped;
  const prevBtn = document.getElementById('btnWebPrevRowDetail');
  const nextBtn = document.getElementById('btnWebNextRowDetail');
  const counterEl = document.getElementById('webRowDetailCounter');
  if (prevBtn) { prevBtn.hidden = false; prevBtn.disabled = clamped <= 0; }
  if (nextBtn) { nextBtn.hidden = false; nextBtn.disabled = clamped >= WEB_DASHBOARD_CARD_IDS.length - 1; }
  if (counterEl) { counterEl.hidden = false; counterEl.textContent = `${clamped + 1} / ${WEB_DASHBOARD_CARD_IDS.length}`; }
}

let currentWebRowDetailTbodyId = '';
let currentWebRowDetailRowIndex = -1;

function stepWebRowDetail(delta) {
  if (currentWebDashboardCardIndex >= 0) {
    const nextIdx = Math.min(WEB_DASHBOARD_CARD_IDS.length - 1, Math.max(0, currentWebDashboardCardIndex + delta));
    if (nextIdx !== currentWebDashboardCardIndex) openWebDashboardCardDetail(nextIdx);
    return;
  }
  let table = currentWebRowDetailTr?.closest('table.hud-table') || null;
  if (!table && currentWebRowDetailTbodyId) {
    table = document.getElementById(currentWebRowDetailTbodyId)?.closest('table.hud-table') || null;
  }
  if (!table) return;
  const rows = getNavigableWebTableRows(table);
  if (!rows.length) return;
  let idx = currentWebRowDetailTr ? rows.indexOf(currentWebRowDetailTr) : -1;
  if (idx < 0 && currentWebRowDetailRowIndex >= 0) {
    idx = Math.min(rows.length - 1, currentWebRowDetailRowIndex);
  }
  const nextIdx = Math.min(rows.length - 1, Math.max(0, (idx < 0 ? 0 : idx) + delta));
  if (nextIdx === idx) return;
  const nextTr = rows[nextIdx];
  if (nextTr.parentElement?.id !== 'explorationBodiesTableBody') {
    nextTr.scrollIntoView({ block: 'nearest' });
  }
  openWebRowDetailFromTr(nextTr);
}
window.stepWebRowDetail = stepWebRowDetail;

function closeWebRowDetail() {
  currentWebDashboardCardIndex = -1;
  currentWebRowDetailTbodyId = '';
  currentWebRowDetailRowIndex = -1;
  const overlay = document.getElementById('webRowDetailOverlay');
  if (overlay) overlay.hidden = true;
}
window.closeWebRowDetail = closeWebRowDetail;

function searchArdentFromRowDetail() {
  const commodity = (window.__webRowDetailArdentCommodity || '').trim();
  if (!commodity) return;
  closeWebRowDetail();
  const invBtn = document.querySelector('nav.tabs button[onclick*="\'inventory\'"]');
  if (invBtn) switchTab('inventory', invBtn);
  const marketSec = document.querySelector('#tab-inventory .module-section[data-section-key="market"]');
  if (marketSec) {
    document.querySelectorAll('#tab-inventory .module-section').forEach(el => el.classList.toggle('active', el === marketSec));
    activeSectionByTab.set('tab-inventory', marketSec.dataset.sectionTitle || null);
    updateSectionTabs();
  }
  const input = document.getElementById('webArdentCommodity');
  if (input) input.value = commodity;
  const sec = document.getElementById('webArdentMarketSection');
  if (sec && typeof sec.scrollIntoView === 'function') sec.scrollIntoView({ behavior: 'smooth', block: 'start' });
  searchWebArdentMarket();
}
window.searchArdentFromRowDetail = searchArdentFromRowDetail;

function onWebRowDetailBackdropClick(e) {
  if (e && e.target && e.target.id === 'webRowDetailOverlay') {
    closeWebRowDetail();
  }
}
window.onWebRowDetailBackdropClick = onWebRowDetailBackdropClick;

async function copyWebRowDetail() {
  if (!currentWebRowDetailText) return;
  try {
    await navigator.clipboard.writeText(currentWebRowDetailText);
    showToast((inputTranslations && inputTranslations.webCopied) || '✓ Copied');
  } catch { }
}
window.copyWebRowDetail = copyWebRowDetail;

document.addEventListener('click', e => {
  if (e.target.closest('button, a, input, select, textarea')) return;
  const tr = e.target.closest('table.hud-table tbody tr');
  if (tr) {
    currentWebDashboardCardIndex = -1;
    openWebRowDetailFromTr(tr);
    return;
  }
  const dashCard = e.target.closest('.dashboard-tappable[data-dash-card]');
  if (dashCard) {
    const idx = WEB_DASHBOARD_CARD_IDS.indexOf(dashCard.getAttribute('data-dash-card') || '');
    if (idx >= 0) openWebDashboardCardDetail(idx);
  }
});

document.addEventListener('keydown', e => {
  const overlay = document.getElementById('webRowDetailOverlay');
  if (!overlay || overlay.hidden) return;
  if (e.key === 'Escape') {
    closeWebRowDetail();
  } else if (e.key === 'ArrowLeft' || e.key === 'ArrowUp') {
    e.preventDefault();
    stepWebRowDetail(-1);
  } else if (e.key === 'ArrowRight' || e.key === 'ArrowDown') {
    e.preventDefault();
    stepWebRowDetail(1);
  }
});

(() => {
  const card = document.querySelector('#webRowDetailOverlay .row-detail-card');
  if (!card) return;
  let swipeStartX = null;
  let swipeStartY = null;
  card.addEventListener('touchstart', e => {
    if ((!currentWebRowDetailTr && currentWebDashboardCardIndex < 0) || !e.changedTouches || e.changedTouches.length !== 1) return;
    swipeStartX = e.changedTouches[0].clientX;
    swipeStartY = e.changedTouches[0].clientY;
  }, { passive: true });
  card.addEventListener('touchend', e => {
    if (swipeStartX === null || swipeStartY === null || (!currentWebRowDetailTr && currentWebDashboardCardIndex < 0) || !e.changedTouches || e.changedTouches.length !== 1) {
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
let webHapticsEnabled = safeStorageGet('hudnopy_web_haptics') !== '0';
let webWakeLockSentinel = null;
let webWakeLockDesired = safeStorageGet('hudnopy_web_wakelock') === '1';
let webWakeLockAutoFromFullscreen = false;

function triggerWebHaptic(kind = 'tap') {
  if (!webHapticsEnabled || typeof navigator === 'undefined' || typeof navigator.vibrate !== 'function') return;
  try {
    if (kind === 'confirm') navigator.vibrate([15, 35, 25]);
    else if (kind === 'warn') navigator.vibrate([35, 30, 35]);
    else navigator.vibrate(15);
  } catch { }
}

function toggleWebHaptics(enabled) {
  webHapticsEnabled = !!enabled;
  safeStorageSet('hudnopy_web_haptics', webHapticsEnabled ? '1' : '0');
  if (webHapticsEnabled) triggerWebHaptic('tap');
}
window.toggleWebHaptics = toggleWebHaptics;

function refreshWebFullscreenButton() {
  const btn = document.getElementById('btnWebFullscreen');
  if (!btn) return;
  const supported = !!(document.fullscreenEnabled || document.webkitFullscreenEnabled);
  btn.hidden = !supported;
  if (!supported) return;
  const active = !!(document.fullscreenElement || document.webkitFullscreenElement);
  btn.classList.toggle('active', active);
  if (!active && webWakeLockAutoFromFullscreen) {
    webWakeLockAutoFromFullscreen = false;
    if (!webWakeLockDesired) releaseWebWakeLock();
  }
}

async function toggleWebFullscreen() {
  triggerWebHaptic('tap');
  const active = !!(document.fullscreenElement || document.webkitFullscreenElement);
  try {
    if (!active) {
      const el = document.documentElement;
      if (el.requestFullscreen) await el.requestFullscreen();
      else if (el.webkitRequestFullscreen) await el.webkitRequestFullscreen();
      if ('wakeLock' in navigator && !webWakeLockDesired && !webWakeLockSentinel) {
        webWakeLockAutoFromFullscreen = true;
        await acquireWebWakeLock();
      }
    } else {
      if (document.exitFullscreen) await document.exitFullscreen();
      else if (document.webkitExitFullscreen) await document.webkitExitFullscreen();
    }
  } catch { }
  refreshWebFullscreenButton();
}
window.toggleWebFullscreen = toggleWebFullscreen;

function refreshWebWakeLockButton() {
  const btn = document.getElementById('btnWebWakeLock');
  if (!btn) return;
  const supported = typeof navigator !== 'undefined' && 'wakeLock' in navigator;
  btn.hidden = !supported;
  if (!supported) return;
  btn.classList.toggle('active', !!webWakeLockSentinel || webWakeLockDesired || webWakeLockAutoFromFullscreen);
}

async function acquireWebWakeLock() {
  if (typeof navigator === 'undefined' || !('wakeLock' in navigator)) return;
  try {
    webWakeLockSentinel = await navigator.wakeLock.request('screen');
    webWakeLockSentinel.addEventListener('release', () => {
      webWakeLockSentinel = null;
      refreshWebWakeLockButton();
    });
  } catch {
    webWakeLockSentinel = null;
  }
  refreshWebWakeLockButton();
}

async function releaseWebWakeLock() {
  if (webWakeLockSentinel) {
    try { await webWakeLockSentinel.release(); } catch { }
    webWakeLockSentinel = null;
  }
  refreshWebWakeLockButton();
}

async function toggleWebWakeLock() {
  triggerWebHaptic('tap');
  webWakeLockAutoFromFullscreen = false;
  if (webWakeLockDesired || webWakeLockSentinel) {
    webWakeLockDesired = false;
    safeStorageSet('hudnopy_web_wakelock', '0');
    await releaseWebWakeLock();
  } else {
    webWakeLockDesired = true;
    safeStorageSet('hudnopy_web_wakelock', '1');
    await acquireWebWakeLock();
  }
}
window.toggleWebWakeLock = toggleWebWakeLock;

function initWebPwaTools() {
  const hapWrap = document.getElementById('webHapticsToggleWrap');
  const hapChk = document.getElementById('webHapticsToggle');
  if (hapWrap && typeof navigator !== 'undefined' && typeof navigator.vibrate === 'function') {
    hapWrap.hidden = false;
    if (hapChk) hapChk.checked = webHapticsEnabled;
  }
  refreshWebFullscreenButton();
  refreshWebWakeLockButton();
  document.addEventListener('fullscreenchange', refreshWebFullscreenButton);
  document.addEventListener('webkitfullscreenchange', refreshWebFullscreenButton);
  document.addEventListener('visibilitychange', () => {
    if (document.visibilityState === 'visible' && (webWakeLockDesired || webWakeLockAutoFromFullscreen) && !webWakeLockSentinel) {
      acquireWebWakeLock();
    }
  });
  if (webWakeLockDesired) acquireWebWakeLock();
}

initWebPwaTools();
checkWebMicrophoneAvailability();
connectWs();
