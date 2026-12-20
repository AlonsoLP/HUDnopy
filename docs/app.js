// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        docs/app.js
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Interactive MFD simulator, theme switcher, i18n, release resolver, and starfield.
// -----------------------------------------------------------------------------

// Interactive & Auto-Rotating HUDnopy App Preview Switcher
const MFD_ROTATE_MS = 5500;
let currentLang = 'en';
let latestReleaseTag = null;
let mfdCurrentIndex = 0;
let mfdTimerId = null;
let mfdPaused = false;
const prefersReducedMotion = Boolean(
  window.matchMedia && window.matchMedia('(prefers-reduced-motion: reduce)').matches
);

function updateReleaseBadge() {
  const badge = document.getElementById('releaseBadgeText');
  if (!badge) return;
  const dict = i18n[currentLang] || i18n.en;
  if (latestReleaseTag) {
    const tpl = dict.releaseBadge || 'RELEASE {tag} AVAILABLE · WINDOWS x64';
    badge.textContent = tpl.replace('{tag}', latestReleaseTag.toUpperCase());
  } else {
    badge.textContent = dict.releaseBadgeFallback || 'WINDOWS x64 · .NET 10 WPF + WEB MFD';
  }
}

function updateMfdStatusMessage() {
  const statusEl = document.getElementById('simStatusMsg');
  if (!statusEl) return;
  const dict = i18n[currentLang] || i18n.en;
  const key = `mfdStatus${mfdCurrentIndex}`;
  statusEl.textContent = dict[key] || dict.mfdStatus0 || '';
}

function switchMfd(index, btn, manual) {
  const screens = document.querySelectorAll('.mfd-screen');
  const tabs = document.querySelectorAll('.mfd-tab');
  if (!screens.length) return;
  mfdCurrentIndex = ((index % screens.length) + screens.length) % screens.length;
  screens.forEach((el, i) => el.classList.toggle('active', i === mfdCurrentIndex));
  tabs.forEach((b, i) => {
    const active = btn ? b === btn : i === mfdCurrentIndex;
    b.classList.toggle('active', active);
    b.setAttribute('aria-selected', active ? 'true' : 'false');
    b.setAttribute('tabindex', active ? '0' : '-1');
  });
  updateMfdStatusMessage();
  restartMfdProgressBar();
  if (manual) scheduleNextMfd();
}

function restartMfdProgressBar() {
  const bar = document.getElementById('mfdProgressBar');
  if (!bar) return;
  bar.style.transition = 'none';
  bar.style.width = '0%';
  if (mfdPaused || prefersReducedMotion || document.hidden) return;
  requestAnimationFrame(() => {
    requestAnimationFrame(() => {
      bar.style.transition = `width ${MFD_ROTATE_MS}ms linear`;
      bar.style.width = '100%';
    });
  });
}

function scheduleNextMfd() {
  if (mfdTimerId) clearTimeout(mfdTimerId);
  mfdTimerId = null;
  if (mfdPaused || prefersReducedMotion || document.hidden) return;
  mfdTimerId = setTimeout(() => {
    switchMfd(mfdCurrentIndex + 1, null, false);
    scheduleNextMfd();
  }, MFD_ROTATE_MS);
}

(function initUiBindings() {
  document.querySelectorAll('.swatch[data-theme-hex]').forEach(btn => {
    btn.addEventListener('click', () => {
      setHudTheme(
        btn.getAttribute('data-theme-hex') || '#FF7100',
        btn.getAttribute('data-theme-rgb') || '255,113,0',
        btn.getAttribute('data-theme-sec') || '#FFB300',
        btn
      );
    });
  });

  const langSel = document.getElementById('langSelect');
  if (langSel) {
    langSel.addEventListener('change', () => setLang(langSel.value));
  }

  const mfdTabs = Array.from(document.querySelectorAll('.mfd-tab[data-mfd-index]'));
  mfdTabs.forEach((btn, idx) => {
    btn.setAttribute('tabindex', btn.classList.contains('active') ? '0' : '-1');
    btn.addEventListener('click', () => {
      const targetIdx = Number(btn.getAttribute('data-mfd-index'));
      if (Number.isInteger(targetIdx)) switchMfd(targetIdx, btn, true);
    });
    btn.addEventListener('keydown', e => {
      let nextIdx = idx;
      if (e.key === 'ArrowRight') nextIdx = (idx + 1) % mfdTabs.length;
      else if (e.key === 'ArrowLeft') nextIdx = (idx - 1 + mfdTabs.length) % mfdTabs.length;
      else if (e.key === 'Home') nextIdx = 0;
      else if (e.key === 'End') nextIdx = mfdTabs.length - 1;
      else return;
      e.preventDefault();
      switchMfd(nextIdx, mfdTabs[nextIdx], true);
      mfdTabs[nextIdx].focus();
    });
  });
})();

(function initMfdAutoRotate() {
  const frame = document.getElementById('hudPreviewFrame');
  if (!frame) return;
  const pauseRotation = () => {
    mfdPaused = true;
    if (mfdTimerId) clearTimeout(mfdTimerId);
    mfdTimerId = null;
    const bar = document.getElementById('mfdProgressBar');
    if (bar) {
      bar.style.transition = 'none';
      bar.style.width = '0%';
    }
  };
  const resumeRotation = () => {
    if (frame.matches(':hover') || frame.contains(document.activeElement) || prefersReducedMotion || document.hidden) {
      return;
    }
    mfdPaused = false;
    restartMfdProgressBar();
    scheduleNextMfd();
  };
  frame.addEventListener('mouseenter', pauseRotation);
  frame.addEventListener('mouseleave', resumeRotation);
  frame.addEventListener('focusin', pauseRotation);
  frame.addEventListener('focusout', () => {
    requestAnimationFrame(resumeRotation);
  });
  document.addEventListener('visibilitychange', () => {
    if (document.hidden) pauseRotation();
    else resumeRotation();
  });
  restartMfdProgressBar();
  scheduleNextMfd();
})();

// Live HUD Theme Switcher
function setHudTheme(hex, rgb, secondary, el) {
  document.documentElement.style.setProperty('--hud-accent', hex);
  document.documentElement.style.setProperty('--hud-accent-rgb', rgb);
  document.documentElement.style.setProperty('--hud-secondary', secondary);
  document.querySelectorAll('.swatch').forEach(s => {
    const active = s === el;
    s.classList.toggle('active', active);
    s.setAttribute('aria-pressed', active ? 'true' : 'false');
  });
}

function setLang(lang, persist = true) {
  const normalized = Object.prototype.hasOwnProperty.call(i18n, lang) ? lang : 'en';
  currentLang = normalized;
  const dict = i18n[normalized] || i18n.en;
  document.documentElement.lang = normalized === 'pt' ? 'pt-BR' : normalized;
  const sel = document.getElementById('langSelect');
  if (sel && sel.value !== normalized) sel.value = normalized;
  document.querySelectorAll('[data-i18n]').forEach(el => {
    const key = el.getAttribute('data-i18n');
    if (dict[key]) el.textContent = dict[key];
  });
  document.querySelectorAll('[data-i18n-html]').forEach(el => {
    const key = el.getAttribute('data-i18n-html');
    if (dict[key]) el.innerHTML = dict[key];
  });
  updateReleaseBadge();
  updateMfdStatusMessage();
  if (persist) {
    try { localStorage.setItem('hudnopy_lang', normalized); } catch (_) {}
  }
}

(function initLanguageDetection() {
  let lang = 'en';
  try {
    const urlLang = new URLSearchParams(window.location.search).get('lang');
    const candidate = urlLang ? urlLang.toLowerCase().split(/[-_]/)[0] : '';
    let saved = '';
    try { saved = localStorage.getItem('hudnopy_lang') || ''; } catch (_) {}
    if (candidate && Object.prototype.hasOwnProperty.call(i18n, candidate)) {
      lang = candidate;
    } else if (saved && Object.prototype.hasOwnProperty.call(i18n, saved)) {
      lang = saved;
    } else {
      const navLangs = (navigator.languages && navigator.languages.length)
        ? navigator.languages
        : [navigator.language || 'en'];
      for (const raw of navLangs) {
        const short = String(raw || '').toLowerCase().split(/[-_]/)[0];
        if (Object.prototype.hasOwnProperty.call(i18n, short)) {
          lang = short;
          break;
        }
      }
    }
  } catch (_) {}
  setLang(lang, false);
})();

// Dynamic GitHub Release Link Resolver (sessionStorage cached 15 min + 5 s timeout)
(function initReleaseResolver() {
  const RELEASE_CACHE_KEY = 'hudnopy_latest_release_v1';
  const RELEASE_CACHE_TTL_MS = 15 * 60 * 1000;
  const allowedPrefix = 'https://github.com/AlonsoLP/HUDnopy/releases/download/';

  function applyReleaseData(rel) {
    if (!rel || typeof rel.tag_name !== 'string' || !/^v\d+\.\d+\.\d+(?:-[0-9A-Za-z.-]+)?$/.test(rel.tag_name)) return false;
    latestReleaseTag = rel.tag_name;
    updateReleaseBadge();
    const btnBottom = document.getElementById('btnDownloadBottom');
    if (btnBottom && typeof rel.html_url === 'string' && rel.html_url.startsWith('https://github.com/AlonsoLP/HUDnopy/releases/')) {
      btnBottom.href = rel.html_url;
    }
    if (Array.isArray(rel.assets)) {
      const exe = rel.assets.find(a => a && a.name && a.name.endsWith('-Setup.exe'));
      const zip = rel.assets.find(a => a && a.name && a.name.endsWith('-portable.zip'));
      const btnSetup = document.getElementById('btnDownloadSetup');
      const btnZip = document.getElementById('btnDownloadZip');
      if (btnSetup && exe && typeof exe.browser_download_url === 'string' && exe.browser_download_url.startsWith(allowedPrefix)) {
        btnSetup.href = exe.browser_download_url;
      }
      if (btnZip && zip && typeof zip.browser_download_url === 'string' && zip.browser_download_url.startsWith(allowedPrefix)) {
        btnZip.href = zip.browser_download_url;
      }
    }
    return true;
  }

  try {
    const raw = sessionStorage.getItem(RELEASE_CACHE_KEY);
    if (raw) {
      const cached = JSON.parse(raw);
      if (cached && typeof cached.ts === 'number' && (Date.now() - cached.ts) < RELEASE_CACHE_TTL_MS && applyReleaseData(cached.rel)) {
        return;
      }
    }
  } catch (_) {}

  const ctrl = typeof AbortController === 'function' ? new AbortController() : null;
  const timerId = ctrl ? setTimeout(() => ctrl.abort(), 5000) : null;
  fetch('https://api.github.com/repos/AlonsoLP/HUDnopy/releases/latest', ctrl ? { signal: ctrl.signal } : undefined)
    .then(r => r.ok ? r.json() : null)
    .then(rel => {
      if (applyReleaseData(rel)) {
        try { sessionStorage.setItem(RELEASE_CACHE_KEY, JSON.stringify({ ts: Date.now(), rel })); } catch (_) {}
      }
    })
    .catch(() => {})
    .finally(() => { if (timerId !== null) clearTimeout(timerId); });
})();

// Lightweight Cockpit Starfield Canvas
(function initStarfield() {
  const canvas = document.getElementById('starfield');
  if (!canvas || !canvas.getContext) return;
  const ctx = canvas.getContext('2d');
  if (!ctx) return;

  let cssW = window.innerWidth;
  let cssH = window.innerHeight;
  let stars = [];
  let rafId = null;
  let resizeTimerId = null;

  function renderFrame(step) {
    ctx.clearRect(0, 0, cssW, cssH);
    for (const st of stars) {
      if (step) {
        st.y -= st.s;
        if (st.y < 0) st.y = cssH;
      }
      ctx.fillStyle = `rgba(242, 245, 250, ${st.a})`;
      ctx.beginPath();
      ctx.arc(st.x, st.y, st.r, 0, Math.PI * 2);
      ctx.fill();
    }
  }

  function resize() {
    cssW = Math.max(1, window.innerWidth);
    cssH = Math.max(1, window.innerHeight);
    const dpr = Math.min(window.devicePixelRatio || 1, 2);
    canvas.width = Math.round(cssW * dpr);
    canvas.height = Math.round(cssH * dpr);
    ctx.setTransform(dpr, 0, 0, dpr, 0, 0);
    stars = Array.from({ length: 90 }, () => ({
      x: Math.random() * cssW,
      y: Math.random() * cssH,
      r: Math.random() * 1.4 + 0.3,
      a: Math.random() * 0.7 + 0.2,
      s: Math.random() * 0.25 + 0.05
    }));
    renderFrame(false);
  }

  window.addEventListener('resize', () => {
    if (resizeTimerId !== null) clearTimeout(resizeTimerId);
    resizeTimerId = setTimeout(() => {
      resizeTimerId = null;
      resize();
    }, 120);
  });
  resize();

  if (prefersReducedMotion) return;

  function draw() {
    if (document.hidden) {
      rafId = null;
      return;
    }
    renderFrame(true);
    rafId = requestAnimationFrame(draw);
  }

  document.addEventListener('visibilitychange', () => {
    if (!document.hidden && rafId === null) {
      rafId = requestAnimationFrame(draw);
    }
  });

  rafId = requestAnimationFrame(draw);
})();
