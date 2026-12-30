// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Web/js/layout-editor.js
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Drag-and-drop, show/hide, resize, Desktop sync, and multi-tablet
//              preset visual layout editor for the HUDnopy Web MFD.
// -----------------------------------------------------------------------------

import { state } from './state.js';
import { formatText, navigateToTabSection, safeStorageGet, safeStorageSet, showToast, switchTab, syncWebQuickToolsBadge } from './utils.js';

const STORAGE_KEY = 'hudnopy_web_mfd_layout_v1';

const DEFAULT_ORDER = [
  'commander', 'location', 'vitals', 'alerts', 'route', 'activity', 'session', 'capi', 'plugins', 'recorder'
];

const CARD_DOM_FALLBACKS = {
  webCapiSummaryCard: 'capi',
  webPluginWidgetsCard: 'plugins',
  webRecorderCard: 'recorder'
};

const PRESET_CONFIGS = {
  flight: {
    order: ['vitals', 'alerts', 'route', 'location', 'commander', 'capi', 'plugins', 'session', 'recorder', 'activity'],
    hidden: ['session', 'recorder', 'activity'],
    wide: ['vitals', 'alerts', 'route'],
    tab: 'dashboard',
    labelKey: 'webLayoutPresetFlight',
    fallbackLabel: 'Flight'
  },
  exobio: {
    order: ['location', 'route', 'vitals', 'commander', 'activity', 'alerts', 'plugins', 'capi', 'session', 'recorder'],
    hidden: ['session', 'capi', 'recorder'],
    wide: ['vitals', 'route', 'activity'],
    tab: 'nav',
    section: 'exploration',
    labelKey: 'webLayoutPresetExobio',
    fallbackLabel: 'Exobiology'
  },
  combat: {
    order: ['vitals', 'alerts', 'commander', 'location', 'activity', 'plugins', 'route', 'session', 'capi', 'recorder'],
    hidden: ['route', 'session', 'capi', 'recorder'],
    wide: ['vitals', 'alerts', 'activity'],
    tab: 'flight',
    section: 'combat',
    labelKey: 'webLayoutPresetCombat',
    fallbackLabel: 'Combat'
  }
};

let _editMode = false;
let _dragState = null;

function getDashboardOverview() {
  return document.querySelector('#tab-dashboard .dashboard-overview');
}

function getAllLayoutCards() {
  const host = getDashboardOverview();
  if (!host) return [];
  return Array.from(host.querySelectorAll(':scope > .hud-card'));
}

function getCardId(card) {
  if (!card) return '';
  if (card.dataset.dashCard) return card.dataset.dashCard;
  if (card.dataset.layoutId) return card.dataset.layoutId;
  if (card.id && CARD_DOM_FALLBACKS[card.id]) return CARD_DOM_FALLBACKS[card.id];
  return card.id || '';
}

function isCardVisibleInGrid(card) {
  return !!card && !card.hidden && !card.classList.contains('layout-user-hidden');
}

function getCardTitle(id, card) {
  const d = state.dashboardTranslations || {};
  const f = state.flightTranslations || {};
  switch (id) {
    case 'commander': return d.commanderAndShip || 'Commander & Ship';
    case 'location': return d.currentLocation || 'Current Location';
    case 'vitals': return f.webLayoutCardVitals || 'Ship Vitals';
    case 'session': return d.sessionStatsTitle || 'Session Stats';
    case 'capi': return f.webLayoutCardCapi || 'Frontier cAPI';
    case 'plugins': return d.pluginWidgetsTitle || 'Plugin Widgets';
    case 'recorder': return f.webLayoutCardRecorder || d.recorderBannerTitle || 'Flight Recorder';
    case 'alerts': return d.visualAlerts || 'Visual Alerts';
    case 'route': return d.nextRoute || 'Next Route Hop';
    case 'activity': return d.recentActivity || 'Recent Activity';
    default: {
      const h3 = card?.querySelector('h3');
      const raw = (h3?.firstChild?.textContent || h3?.textContent || id).trim();
      return raw.slice(0, 28);
    }
  }
}

function readLayoutPrefs() {
  const raw = safeStorageGet(STORAGE_KEY);
  if (!raw) return { preset: 'default', order: [], hidden: [], wide: null };
  try {
    const parsed = JSON.parse(raw);
    return {
      preset: typeof parsed.preset === 'string' ? parsed.preset : 'default',
      order: Array.isArray(parsed.order) ? parsed.order : [],
      hidden: Array.isArray(parsed.hidden) ? parsed.hidden : [],
      wide: Array.isArray(parsed.wide) ? parsed.wide : null
    };
  } catch {
    return { preset: 'default', order: [], hidden: [], wide: null };
  }
}

function writeLayoutPrefs(prefs) {
  safeStorageSet(STORAGE_KEY, JSON.stringify(prefs));
}

function applyToolbarTooltips(bar, fl) {
  if (!bar) return;
  const drag = bar.querySelector('[data-layout-drag]');
  const prev = bar.querySelector('[data-action="layout-move-card"][data-dir="-1"]');
  const next = bar.querySelector('[data-action="layout-move-card"][data-dir="1"]');
  const resize = bar.querySelector('[data-action="layout-resize-card"]');
  const hide = bar.querySelector('[data-action="layout-hide-card"]');
  if (drag) drag.title = fl.webLayoutDragTip || 'Drag to reorder';
  if (prev) prev.title = fl.webLayoutMovePrevTip || 'Move panel earlier';
  if (next) next.title = fl.webLayoutMoveNextTip || 'Move panel later';
  if (resize) resize.title = fl.webLayoutResizeTip || 'Toggle half / full width';
  if (hide) hide.title = fl.webLayoutHideTip || 'Hide panel';
}

function ensureCardIdsAndToolbars() {
  const fl = state.flightTranslations || {};
  for (const card of getAllLayoutCards()) {
    const id = getCardId(card);
    if (!id) continue;
    card.dataset.layoutId = id;
    if (!card.dataset.defaultWide) {
      card.dataset.defaultWide = card.classList.contains('wide-card') ? '1' : '0';
    }
    let bar = card.querySelector(':scope > .layout-card-toolbar');
    if (!bar) {
      bar = document.createElement('div');
      bar.className = 'layout-card-toolbar';
      bar.dataset.stopPropagation = 'true';

      const handle = document.createElement('button');
      handle.type = 'button';
      handle.className = 'deck-button layout-drag-handle';
      handle.style.minHeight = '38px';
      handle.textContent = '⋮⋮';
      handle.dataset.layoutDrag = id;
      handle.dataset.stopPropagation = 'true';

      const leftBtn = document.createElement('button');
      leftBtn.type = 'button';
      leftBtn.className = 'deck-button';
      leftBtn.style.minHeight = '38px';
      leftBtn.textContent = '◀';
      leftBtn.dataset.action = 'layout-move-card';
      leftBtn.dataset.cardId = id;
      leftBtn.dataset.dir = '-1';
      leftBtn.dataset.stopPropagation = 'true';

      const rightBtn = document.createElement('button');
      rightBtn.type = 'button';
      rightBtn.className = 'deck-button';
      rightBtn.style.minHeight = '38px';
      rightBtn.textContent = '▶';
      rightBtn.dataset.action = 'layout-move-card';
      rightBtn.dataset.cardId = id;
      rightBtn.dataset.dir = '1';
      rightBtn.dataset.stopPropagation = 'true';

      const sizeBtn = document.createElement('button');
      sizeBtn.type = 'button';
      sizeBtn.className = 'deck-button';
      sizeBtn.style.minHeight = '38px';
      sizeBtn.textContent = '⤢';
      sizeBtn.dataset.action = 'layout-resize-card';
      sizeBtn.dataset.cardId = id;
      sizeBtn.dataset.stopPropagation = 'true';

      const hideBtn = document.createElement('button');
      hideBtn.type = 'button';
      hideBtn.className = 'deck-button';
      hideBtn.style.minHeight = '38px';
      hideBtn.textContent = '✕';
      hideBtn.dataset.action = 'layout-hide-card';
      hideBtn.dataset.cardId = id;
      hideBtn.dataset.stopPropagation = 'true';

      bar.append(handle, leftBtn, rightBtn, sizeBtn, hideBtn);
      card.prepend(bar);
    }
    applyToolbarTooltips(bar, fl);
  }
}

function updateActivePresetHighlight(presetName) {
  const bar = document.getElementById('webLayoutEditorBar');
  if (!bar) return;
  const active = (presetName || 'default').toLowerCase();
  bar.querySelectorAll('[data-preset-btn]').forEach(btn => {
    btn.classList.toggle('preset-active', btn.dataset.presetBtn === active);
  });
}

function renderHiddenTray(hiddenSet) {
  const tray = document.getElementById('webLayoutHiddenTray');
  if (!tray) return;
  tray.replaceChildren();
  const chips = [];
  for (const card of getAllLayoutCards()) {
    const id = getCardId(card);
    if (!hiddenSet.has(id) || card.hidden) continue;
    const chip = document.createElement('button');
    chip.type = 'button';
    chip.className = 'deck-button layout-hidden-chip';
    chip.style.minHeight = '38px';
    chip.dataset.action = 'layout-show-card';
    chip.dataset.cardId = id;
    chip.textContent = `+ ${getCardTitle(id, card)}`;
    chips.push(chip);
  }
  const chipsAdded = chips.length;
  if (chipsAdded === 0) {
    tray.hidden = true;
    return;
  }
  tray.hidden = false;
  const label = document.createElement('span');
  label.style.color = 'var(--hud-muted)';
  label.style.fontSize = '0.82rem';
  label.textContent = (state.flightTranslations && state.flightTranslations.webLayoutHiddenLabel) || 'Hidden:';
  tray.append(label, ...chips);
}

function applySavedWebLayout() {
  const host = getDashboardOverview();
  if (!host) return;
  ensureCardIdsAndToolbars();
  const prefs = readLayoutPrefs();
  const cards = getAllLayoutCards();
  const cardsById = new Map();
  for (const card of cards) {
    cardsById.set(getCardId(card), card);
  }

  const orderedIds = prefs.order.length > 0 ? prefs.order : DEFAULT_ORDER;
  const orderedSet = new Set(orderedIds);
  for (const id of orderedIds) {
    const el = cardsById.get(id);
    if (el) host.appendChild(el);
  }
  for (const card of cards) {
    const id = getCardId(card);
    if (!orderedSet.has(id)) host.appendChild(card);
  }

  const hiddenSet = new Set(prefs.hidden);
  const wideSet = prefs.wide ? new Set(prefs.wide) : null;
  for (const card of cards) {
    const id = getCardId(card);
    card.classList.toggle('layout-user-hidden', hiddenSet.has(id));
    if (wideSet) {
      card.classList.toggle('wide-card', wideSet.has(id));
    } else {
      card.classList.toggle('wide-card', card.dataset.defaultWide === '1');
    }
  }
  renderHiddenTray(hiddenSet);
  updateActivePresetHighlight(prefs.preset);
}

export function refreshWebLayoutLocalization() {
  const fl = state.flightTranslations || {};
  for (const card of getAllLayoutCards()) {
    applyToolbarTooltips(card.querySelector(':scope > .layout-card-toolbar'), fl);
  }
  const prefs = readLayoutPrefs();
  renderHiddenTray(new Set(prefs.hidden));
}

function snapshotDomToPrefs(presetName) {
  const current = readLayoutPrefs();
  const order = [];
  const hidden = [];
  const wide = [];
  for (const card of getAllLayoutCards()) {
    const id = getCardId(card);
    if (!id) continue;
    order.push(id);
    if (card.classList.contains('layout-user-hidden')) hidden.push(id);
    if (card.classList.contains('wide-card')) wide.push(id);
  }
  const finalPreset = presetName || current.preset || 'default';
  writeLayoutPrefs({ preset: finalPreset, order, hidden, wide });
  updateActivePresetHighlight(finalPreset);
}

function cancelActiveDrag() {
  if (!_dragState) return;
  const { card, target, handle, pointerId } = _dragState;
  card.classList.remove('layout-dragging');
  if (target) target.classList.remove('layout-drop-target');
  if (handle && pointerId !== undefined) {
    try { handle.releasePointerCapture(pointerId); } catch { }
  }
  _dragState = null;
}

export function toggleWebLayoutEditor(forceState) {
  _editMode = typeof forceState === 'boolean' ? forceState : !_editMode;
  if (!_editMode) cancelActiveDrag();
  ensureCardIdsAndToolbars();
  document.body.classList.toggle('layout-edit-mode', _editMode);
  const bar = document.getElementById('webLayoutEditorBar');
  const btn = document.getElementById('btnWebLayoutEditor');
  if (bar) bar.hidden = !_editMode;
  if (btn) {
    btn.classList.toggle('active', _editMode);
    btn.setAttribute('aria-pressed', _editMode ? 'true' : 'false');
  }
  syncWebQuickToolsBadge();
  if (_editMode) {
    const dashTab = document.querySelector('.tabs button[data-arg="dashboard"]');
    if (dashTab && !dashTab.classList.contains('active')) {
      switchTab('dashboard', dashTab);
    }
    updateActivePresetHighlight(readLayoutPrefs().preset);
  }
}

export function moveWebLayoutCard(cardId, delta) {
  const host = getDashboardOverview();
  if (!host || !cardId) return;
  const visibleCards = getAllLayoutCards().filter(isCardVisibleInGrid);
  const idx = visibleCards.findIndex(c => getCardId(c) === cardId);
  if (idx < 0) return;
  const targetIdx = Math.max(0, Math.min(visibleCards.length - 1, idx + (delta < 0 ? -1 : 1)));
  if (targetIdx === idx) return;
  const moving = visibleCards[idx];
  const ref = visibleCards[targetIdx];
  if (delta < 0) host.insertBefore(moving, ref);
  else host.insertBefore(moving, ref.nextSibling);
  snapshotDomToPrefs('custom');
}

export function toggleWebLayoutCardSize(cardId) {
  const card = getAllLayoutCards().find(c => getCardId(c) === cardId);
  if (!card) return;
  card.classList.toggle('wide-card');
  snapshotDomToPrefs('custom');
}

export function setWebLayoutCardVisibility(cardId, visible) {
  const card = getAllLayoutCards().find(c => getCardId(c) === cardId);
  if (!card) return;
  card.classList.toggle('layout-user-hidden', !visible);
  snapshotDomToPrefs('custom');
  renderHiddenTray(new Set(readLayoutPrefs().hidden));
}

export function resetWebLayout() {
  safeStorageSet(STORAGE_KEY, '');
  applySavedWebLayout();
  const fl = state.flightTranslations || {};
  const label = fl.webLayoutPresetDefault || 'Default';
  const fmt = fl.webLayoutPresetAppliedToast || 'Layout preset applied: {0}';
  showToast(`⊞ ${formatText(fmt, label)}`);
}

export function copyDesktopLayoutToWeb() {
  const desk = state.lastPayload?.desktopDashboardLayout;
  if (!desk || typeof desk !== 'object') {
    showToast(state.flightTranslations?.webDesktopLayoutNotLoadedToast || '⚠ Desktop layout not loaded yet.');
    return false;
  }
  const preset = typeof desk.preset === 'string' && desk.preset ? desk.preset : 'default';
  const order = Array.isArray(desk.order) ? [...desk.order] : [];
  const hidden = Array.isArray(desk.hidden) ? [...desk.hidden] : [];
  const wide = Array.isArray(desk.wide) ? [...desk.wide] : null;
  if (order.length === 0 && hidden.length === 0 && !wide && preset === 'default') {
    safeStorageSet(STORAGE_KEY, '');
  } else {
    writeLayoutPrefs({ preset, order, hidden, wide });
  }
  applySavedWebLayout();
  const fl = state.flightTranslations || {};
  showToast(fl.webLayoutCopyPcToast || 'Applied desktop panel layout to this device.');
  return true;
}

export function applyWebLayoutPreset(preset) {
  const host = getDashboardOverview();
  if (!host) return;
  const name = (preset || 'default').toLowerCase();
  const fl = state.flightTranslations || {};
  if (name === 'default') {
    resetWebLayout();
    return;
  }

  const cfg = PRESET_CONFIGS[name];
  if (!cfg) return;
  writeLayoutPrefs({
    preset: name,
    order: [...cfg.order],
    hidden: [...cfg.hidden],
    wide: [...cfg.wide]
  });
  applySavedWebLayout();

  if (!_editMode && cfg.tab) {
    navigateToTabSection(cfg.tab, cfg.section || null);
  }

  const label = fl[cfg.labelKey] || cfg.fallbackLabel;
  const fmt = fl.webLayoutPresetAppliedToast || 'Layout preset applied: {0}';
  showToast(`⊞ ${formatText(fmt, label)}`);
}

export function initWebLayoutEditor() {
  applySavedWebLayout();

  const host = getDashboardOverview();
  if (host && !host.dataset.dragBound) {
    host.dataset.dragBound = '1';
    host.addEventListener('pointerdown', e => {
      if (!_editMode || !e.isPrimary || (e.pointerType === 'mouse' && e.button !== 0)) return;
      const handle = e.target instanceof Element ? e.target.closest('[data-layout-drag]') : null;
      if (!handle) return;
      const card = handle.closest('.hud-card');
      if (!card) return;
      e.preventDefault();
      try { handle.setPointerCapture(e.pointerId); } catch { }
      _dragState = { card, id: getCardId(card), target: null, handle, pointerId: e.pointerId };
      card.classList.add('layout-dragging');
    });

    host.addEventListener('pointermove', e => {
      if (!_editMode || !_dragState || e.pointerId !== _dragState.pointerId) return;
      const dragged = _dragState.card;
      const prevPe = dragged.style.pointerEvents;
      dragged.style.pointerEvents = 'none';
      const el = document.elementFromPoint(e.clientX, e.clientY);
      dragged.style.pointerEvents = prevPe;

      const overCard = el instanceof Element ? el.closest('#tab-dashboard .dashboard-overview > .hud-card') : null;
      if (_dragState.target && _dragState.target !== overCard) {
        _dragState.target.classList.remove('layout-drop-target');
      }
      if (overCard && overCard !== dragged && isCardVisibleInGrid(overCard)) {
        overCard.classList.add('layout-drop-target');
        _dragState.target = overCard;
      } else {
        _dragState.target = null;
      }
    });

    const endDrag = (e) => {
      if (!_dragState || (e && e.pointerId !== undefined && e.pointerId !== _dragState.pointerId)) return;
      const { card, target, handle, pointerId } = _dragState;
      card.classList.remove('layout-dragging');
      if (handle && pointerId !== undefined) {
        try { handle.releasePointerCapture(pointerId); } catch { }
      }
      if (target) {
        target.classList.remove('layout-drop-target');
        const cards = getAllLayoutCards();
        const fromIdx = cards.indexOf(card);
        const toIdx = cards.indexOf(target);
        if (fromIdx >= 0 && toIdx >= 0 && fromIdx !== toIdx) {
          host.insertBefore(card, fromIdx < toIdx ? target.nextSibling : target);
          snapshotDomToPrefs('custom');
        }
      }
      _dragState = null;
    };
    window.addEventListener('pointerup', endDrag);
    window.addEventListener('pointercancel', endDrag);
    host.addEventListener('lostpointercapture', endDrag);
  }

  if (!document.body.dataset.layoutEscBound) {
    document.body.dataset.layoutEscBound = '1';
    document.addEventListener('keydown', e => {
      if (e.key === 'Escape' && _editMode) {
        toggleWebLayoutEditor(false);
      }
    });
  }

  try {
    const presetParam = new URLSearchParams(window.location.search).get('preset');
    if (presetParam) applyWebLayoutPreset(presetParam);
  } catch { }
}
