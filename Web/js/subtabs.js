// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Web/js/subtabs.js
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Zero-import ES module managing MFD deck sub-tabs, sessionStorage
//              selection persistence, WAI-ARIA keyboard navigation, and live badges.
// -----------------------------------------------------------------------------

const STORAGE_PREFIX = 'hudnopy_subtab_';

function safeSessionGet(key) {
  try {
    return window.sessionStorage ? window.sessionStorage.getItem(key) : null;
  } catch {
    return null;
  }
}

function safeSessionSet(key, value) {
  try {
    if (window.sessionStorage) window.sessionStorage.setItem(key, value);
  } catch {
    // Ignore storage errors in restricted contexts.
  }
}

function getGroupButtons(group) {
  return Array.from(document.querySelectorAll(`.hud-subtab-btn[data-subtab-group="${group}"]`));
}

function getGroupPanels(group) {
  return Array.from(document.querySelectorAll(`.hud-subtab-panel[data-subtab-group="${group}"]`));
}

export function selectSubTab(group, key, persist = true) {
  if (!group || !key) return;
  const buttons = getGroupButtons(group);
  const panels = getGroupPanels(group);
  if (buttons.length === 0 || panels.length === 0) return;

  const visibleButtons = buttons.filter(b => !b.hidden);
  const hasTarget = visibleButtons.some(b => b.dataset.subtab === key) && panels.some(p => p.dataset.subtabPanel === key);
  const resolvedKey = hasTarget ? key : (visibleButtons[0] || buttons[0]).dataset.subtab;
  if (!resolvedKey) return;

  for (const btn of buttons) {
    const active = btn.dataset.subtab === resolvedKey;
    btn.classList.toggle('active', active);
    btn.setAttribute('aria-selected', active ? 'true' : 'false');
    btn.setAttribute('tabindex', active ? '0' : '-1');
  }
  for (const panel of panels) {
    const active = panel.dataset.subtabPanel === resolvedKey;
    panel.classList.toggle('active', active);
    panel.hidden = !active;
  }

  if (persist) safeSessionSet(`${STORAGE_PREFIX}${group}`, resolvedKey);
}

export function getActiveSubTab(group) {
  if (!group) return null;
  const activeBtn = document.querySelector(`.hud-subtab-btn.active[data-subtab-group="${group}"]`);
  return activeBtn ? (activeBtn.dataset.subtab || null) : null;
}

export function initSubTabs() {
  const groups = new Set();
  for (const el of document.querySelectorAll('.hud-subtabs[data-subtab-group]')) {
    const group = el.dataset.subtabGroup;
    if (!group) continue;
    groups.add(group);
    if (!el.dataset.subtabKeysBound) {
      el.dataset.subtabKeysBound = '1';
      el.addEventListener('keydown', (e) => {
        if (e.key !== 'ArrowLeft' && e.key !== 'ArrowRight' && e.key !== 'Home' && e.key !== 'End') return;
        const visible = getGroupButtons(group).filter(b => !b.hidden);
        if (visible.length === 0) return;
        const curIdx = Math.max(0, visible.findIndex(b => b === document.activeElement || b.classList.contains('active')));
        let nextIdx = curIdx;
        if (e.key === 'ArrowRight') nextIdx = (curIdx + 1) % visible.length;
        else if (e.key === 'ArrowLeft') nextIdx = (curIdx - 1 + visible.length) % visible.length;
        else if (e.key === 'Home') nextIdx = 0;
        else if (e.key === 'End') nextIdx = visible.length - 1;
        e.preventDefault();
        const nextBtn = visible[nextIdx];
        if (nextBtn) {
          nextBtn.click();
          nextBtn.focus();
        }
      });
    }
  }
  for (const group of groups) {
    const remembered = safeSessionGet(`${STORAGE_PREFIX}${group}`);
    const buttons = getGroupButtons(group);
    const visibleButtons = buttons.filter(b => !b.hidden);
    const initial = remembered && visibleButtons.some(b => b.dataset.subtab === remembered)
      ? remembered
      : (visibleButtons.find(b => b.classList.contains('active'))?.dataset.subtab || visibleButtons[0]?.dataset.subtab || buttons[0]?.dataset.subtab);
    if (initial) selectSubTab(group, initial, false);
  }
}

export function setSubTabBadge(group, key, count, options = {}) {
  if (!group || !key) return;
  const badge = document.querySelector(`[data-subtab-badge="${group}:${key}"]`);
  if (!badge) return;

  const num = Number.isFinite(count) ? Math.max(0, Math.trunc(count)) : 0;
  const isAlert = !!options.isAlert;
  const customText = typeof options.customText === 'string' && options.customText.length > 0
    ? options.customText
    : '';
  const visible = num > 0 || isAlert || customText.length > 0;

  badge.hidden = !visible;
  if (!visible) {
    badge.textContent = '';
    badge.classList.remove('is-active', 'is-alert');
    return;
  }

  badge.textContent = customText || String(num);
  badge.classList.toggle('is-alert', isAlert);
  badge.classList.toggle('is-active', !isAlert && num > 0);
}

export function countTableBodyRows(tbodyId) {
  const tbody = document.getElementById(tbodyId);
  if (!tbody) return 0;
  for (let cur = tbody.parentElement; cur && !cur.classList.contains('hud-subtab-panel'); cur = cur.parentElement) {
    if (cur.hidden) return 0;
  }
  let count = 0;
  for (const row of tbody.rows) {
    if (row.hidden) continue;
    if (row.cells.length === 1 && row.cells[0].colSpan > 1) continue;
    count++;
  }
  return count;
}
