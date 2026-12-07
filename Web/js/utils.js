// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Web/js/utils.js
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Formatting, storage, escaping, HTTP helpers, CSV parsing, and tab utilities.
// -----------------------------------------------------------------------------

import { state, SECTION_ICONS } from './state.js';

export function formatNumber(n) {
  const num = Number(n);
  if (!Number.isFinite(num)) return '0';
  return formatCount(num);
}

export function formatText(template, ...args) {
  return String(template ?? '').replace(/\{(\d+)\}/g, (_, i) => String(args[Number(i)] ?? ''));
}

export function isValidCssHexColor(val) {
  return typeof val === 'string' && /^#[0-9a-f]{3}(?:[0-9a-f]{3})?$/i.test(val.trim());
}


export function safeStorageGet(key, fallback = null) {
  try {
    return typeof localStorage !== 'undefined' ? localStorage.getItem(key) : fallback;
  } catch {
    return fallback;
  }
}

export function safeStorageSet(key, value) {
  try {
    if (typeof localStorage !== 'undefined') localStorage.setItem(key, String(value));
  } catch { }
}

export function safeHttpsUrl(raw) {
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

export function safeCsvCell(value) {
  const s = String(value ?? '');
  const guarded = /^[=+\-@\t\r]/.test(s) ? `'${s}` : s;
  return `"${guarded.replace(/"/g, '""')}"`;
}

export async function safeReadJson(resp) {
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

export function reportWebClientError(message, source, stack) {
  const nowMin = Math.floor(Date.now() / 60000);
  if (nowMin !== state.webErrorWindowMinute) {
    state.webErrorWindowMinute = nowMin;
    state.webErrorReportsInWindow = 0;
  }
  if (state.webErrorReportsInWindow >= 5) return;
  state.webErrorReportsInWindow++;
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

export function initGlobalErrorHandlers() {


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

}

export function escapeHtml(value) {
  return String(value ?? '')
    .replace(/&/g, '&amp;')
    .replace(/</g, '&lt;')
    .replace(/>/g, '&gt;')
    .replace(/"/g, '&quot;')
    .replace(/'/g, '&#39;');
}
export function switchTab(tabId, btn) {
  document.querySelectorAll('.tab-view').forEach(el => el.classList.remove('active'));
  document.querySelectorAll('nav.tabs button').forEach(el => el.classList.remove('active'));
  const targetTabEl = document.getElementById('tab-' + tabId);
  if (!targetTabEl) return;
  targetTabEl.classList.add('active');
  if (btn) btn.classList.add('active');
  const sections = [...targetTabEl.querySelectorAll('.module-section')];
  const key = `tab-${tabId}`;
  const remembered = state.activeSectionByTab.get(key);
  const validRemembered = remembered && sections.some(s => s.dataset.sectionTitle === remembered);
  if (!validRemembered) {
    const firstTitle = sections[0]?.dataset.sectionTitle || null;
    state.activeSectionByTab.set(key, firstTitle);
    sections.forEach((section, index) => {
      section.classList.toggle('active', index === 0);
    });
  } else {
    sections.forEach(section => {
      section.classList.toggle('active', section.dataset.sectionTitle === remembered);
    });
  }
  updateSectionTabs();
}


export function updateSectionTabs() {
  const activeTab = document.querySelector('.tab-view.active');
  const sectionTabs = document.getElementById('sectionTabs');
  if (!sectionTabs) return;
  sectionTabs.replaceChildren();
  const sections = activeTab ? [...activeTab.querySelectorAll('.module-section')] : [];
  sectionTabs.classList.toggle('section-tabs-empty', sections.length <= 1);
  if (sections.length <= 1) return;

  const rememberedSection = state.activeSectionByTab.get(activeTab?.id);
  const selectedSection = sections.find(section => section.dataset.sectionTitle === rememberedSection)
    || sections.find(section => section.classList.contains('active'))
    || sections[0];

  const activeLabel = document.createElement('span');
  activeLabel.className = 'section-active-label';

  sections.forEach((section, index) => {
    const isSelected = section === selectedSection;
    section.classList.toggle('active', isSelected);
    const key = section.dataset.sectionKey;
    if (key && state.sectionLanguage && !Object.prototype.hasOwnProperty.call(state.sectionTranslations, key))
      console.error(`Missing section translation: ${key}`);
    const label = state.sectionTranslations[key] || section.dataset.sectionLabel || section.dataset.sectionTitle || `Section ${index + 1}`;
    if (isSelected) activeLabel.textContent = label;

    const button = document.createElement('button');
    button.type = 'button';
    button.className = 'section-icon-btn';
    button.textContent = (key && SECTION_ICONS[key]) ? SECTION_ICONS[key] : String(index + 1);
    button.title = label;
    button.setAttribute('aria-label', label);
    if (state.sectionLanguage && ((key && state.sectionTranslations[key]) || section.dataset.sectionLabel)) button.lang = state.sectionLanguage;
    button.classList.toggle('active', isSelected);
    button.addEventListener('click', () => {
      if (activeTab) state.activeSectionByTab.set(activeTab.id, section.dataset.sectionTitle);
      sections.forEach(item => item.classList.toggle('active', item === section));
      sectionTabs.querySelectorAll('button').forEach(item => item.classList.toggle('active', item === button));
      activeLabel.textContent = label;
    });
    sectionTabs.append(button);
  });
  sectionTabs.append(activeLabel);
}

export function showToast(msg) {
  const t = document.getElementById('toast');
  if (!t) return;
  t.textContent = msg;
  t.classList.add('show');
  clearTimeout(state.toastTimer);
  state.toastTimer = setTimeout(() => t.classList.remove('show'), 2400);
}

export function renderTableRows(tableBodyId, items, columns, emptyText) {
  const body = document.getElementById(tableBodyId);
  if (!body) return;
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


export const formatCount = value => {
  const lang = state.sectionLanguage || 'en-GB';
  if (state.cachedNumberFormatLang !== lang || !state.cachedNumberFormatter) {
    state.cachedNumberFormatLang = lang;
    state.cachedNumberFormatter = new Intl.NumberFormat(lang);
  }
  return state.cachedNumberFormatter.format(value ?? 0);
};


export const filterCategoryKey = value => value && value.trim() ? value : '\u0001';
export const marketCategoryKey = item => filterCategoryKey(item.Category?.trim() ? item.Category : item.DisplayCategory);

export function updateFilterCategories(id, entries) {
  const select = document.getElementById(id);
  if (!select) return;
  const selected = select.value;
  const oldLabel = select.selectedOptions[0]?.textContent;
  const categories = new Map();
  entries.forEach(([key, label]) => {
    if (!categories.has(key)) categories.set(key, label || '—');
  });
  if (selected && !categories.has(selected) && oldLabel) categories.set(selected, oldLabel);
  const options = [['', state.materialTranslations.allCategories], ...Array.from(categories)
    .sort((a, b) => a[1].localeCompare(b[1], state.sectionLanguage))];
  if (select.options.length === options.length &&
    options.every(([value, label], index) => select.options[index].value === value && select.options[index].textContent === label))
    return;
  select.replaceChildren(...options.map(([value, label]) => new Option(label, value)));
  select.value = selected;
}


export async function postWebJson(url, payload) {
  try {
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
  } catch (err) {
    const msg = err && err.message ? err.message : String(err);
    showToast(`⚠ ${msg}`);
    return { ok: false, success: false, message: msg };
  }
}


export function openWebInaraCurrentSystem() {
  const sys = state.lastPayload?.state?.CurrentSystem;
  if (!sys) return;
  window.open(`https://inara.cz/elite/starsystem/?search=${encodeURIComponent(sys)}`, '_blank', 'noopener,noreferrer');
}



export async function runWebTableQuery(url, statusId, tbodyId, loadingText, itemsKey, rowBuilder, statusFormatter) {
  const status = document.getElementById(statusId);
  const tbody = document.getElementById(tbodyId);
  const seqKey = tbodyId || statusId;
  const mySeq = (state.webTableQuerySeqByTarget.get(seqKey) || 0) + 1;
  state.webTableQuerySeqByTarget.set(seqKey, mySeq);
  if (status) status.textContent = loadingText;
  if (tbody) tbody.replaceChildren();
  try {
    const resp = await fetch(url);
    const data = await safeReadJson(resp);
    if (state.webTableQuerySeqByTarget.get(seqKey) !== mySeq) return null;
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
      if (Array.isArray(rowBuilder)) {
        renderTableRows(tbodyId, items, rowBuilder, '');
      } else {
        tbody.innerHTML = items.map(rowBuilder).join('');
      }
      const wrap = tbody.closest('.table-scroll');
      if (wrap) wrap.hidden = items.length === 0;
    }
    return data;
  } catch (err) {
    if (state.webTableQuerySeqByTarget.get(seqKey) !== mySeq) return null;
    if (status) status.textContent = `⚠ ${String(err)}`;
    showToast(`⚠ ${String(err)}`);
    return null;
  }
}


export function statusHealthClass(status, enabled) {
  if (!enabled) return 'status-off';
  if (status === 'ok') return 'status-ok';
  if (status === 'error') return 'status-error';
  if (status === 'warn') return 'status-warn';
  return 'status-off';
}


export function ensureWebVizBars(containerId, count) {
  const host = document.getElementById(containerId);
  if (!host || host.children.length === count) return;
  const html = [];
  for (let i = 0; i < count; i++) {
    const scale = (0.45 + 0.52 * Math.abs(Math.sin(i * 0.72 + 0.5))).toFixed(2);
    const delay = ((i * 0.08) % 0.75).toFixed(2);
    const dur = (0.55 + (i % 5) * 0.11).toFixed(2);
    html.push(`<span class="audio-viz-bar" style="--eq-scale:${scale};animation-delay:-${delay}s;animation-duration:${dur}s;"></span>`);
  }
  host.innerHTML = html.join('');
}


export function parseCsvRow(line) {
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

export function initWebInputConstraints() {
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
      if (e.ctrlKey || e.metaKey || e.altKey || navKeys.has(e.key) || e.key === 'Unidentified' || e.key.length > 1) return;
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


export function copyWebQuickText(text) {
  if (!text) return;
  if (navigator.clipboard && navigator.clipboard.writeText) {
    navigator.clipboard.writeText(text).then(() => showToast(`✓ 📋 ${text}`)).catch(() => { });
  }
}

