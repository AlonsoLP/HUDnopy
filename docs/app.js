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
let mfdCurrentIndex = 0;
let mfdTimerId = null;
let mfdPaused = false;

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
  tabs.forEach((b, i) => b.classList.toggle('active', btn ? b === btn : i === mfdCurrentIndex));
  updateMfdStatusMessage();
  restartMfdProgressBar();
  if (manual) scheduleNextMfd();
}

function restartMfdProgressBar() {
  const bar = document.getElementById('mfdProgressBar');
  if (!bar) return;
  bar.style.transition = 'none';
  bar.style.width = '0%';
  if (mfdPaused) return;
  requestAnimationFrame(() => {
    requestAnimationFrame(() => {
      bar.style.transition = `width ${MFD_ROTATE_MS}ms linear`;
      bar.style.width = '100%';
    });
  });
}

function scheduleNextMfd() {
  if (mfdTimerId) clearTimeout(mfdTimerId);
  if (mfdPaused) return;
  mfdTimerId = setTimeout(() => {
    switchMfd(mfdCurrentIndex + 1, null, false);
    scheduleNextMfd();
  }, MFD_ROTATE_MS);
}

(function initMfdAutoRotate() {
  const frame = document.getElementById('hudPreviewFrame');
  if (!frame) return;
  frame.addEventListener('mouseenter', () => {
    mfdPaused = true;
    if (mfdTimerId) clearTimeout(mfdTimerId);
    const bar = document.getElementById('mfdProgressBar');
    if (bar) {
      bar.style.transition = 'none';
      bar.style.width = '0%';
    }
  });
  frame.addEventListener('mouseleave', () => {
    mfdPaused = false;
    restartMfdProgressBar();
    scheduleNextMfd();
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
    if (dict[key]) el.innerHTML = dict[key];
  });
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
    const saved = localStorage.getItem('hudnopy_lang') || '';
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

// Dynamic GitHub Release Link Resolver
fetch('https://api.github.com/repos/AlonsoLP/HUDnopy/releases/latest')
  .then(r => r.ok ? r.json() : null)
  .then(rel => {
    if (!rel || !rel.tag_name) return;
    const badge = document.getElementById('releaseBadgeText');
    if (badge) badge.textContent = `RELEASE ${rel.tag_name.toUpperCase()} AVAILABLE · WINDOWS x64`;
    if (Array.isArray(rel.assets)) {
      const exe = rel.assets.find(a => a.name && a.name.endsWith('-Setup.exe'));
      const zip = rel.assets.find(a => a.name && a.name.endsWith('-portable.zip'));
      const allowedPrefix = 'https://github.com/AlonsoLP/HUDnopy/releases/download/';
      const btnSetup = document.getElementById('btnDownloadSetup');
      const btnZip = document.getElementById('btnDownloadZip');
      if (btnSetup && exe && typeof exe.browser_download_url === 'string' && exe.browser_download_url.startsWith(allowedPrefix)) {
        btnSetup.href = exe.browser_download_url;
      }
      if (btnZip && zip && typeof zip.browser_download_url === 'string' && zip.browser_download_url.startsWith(allowedPrefix)) {
        btnZip.href = zip.browser_download_url;
      }
    }
  })
  .catch(() => {});

// Lightweight Cockpit Starfield Canvas
(function initStarfield() {
  const canvas = document.getElementById('starfield');
  if (!canvas || !canvas.getContext) return;
  const ctx = canvas.getContext('2d');
  if (!ctx) return;

  const reducedMotion = window.matchMedia && window.matchMedia('(prefers-reduced-motion: reduce)').matches;
  let stars = [];
  let rafId = null;

  function renderFrame(step) {
    ctx.clearRect(0, 0, canvas.width, canvas.height);
    for (const st of stars) {
      if (step) {
        st.y -= st.s;
        if (st.y < 0) st.y = canvas.height;
      }
      ctx.fillStyle = `rgba(242, 245, 250, ${st.a})`;
      ctx.beginPath();
      ctx.arc(st.x, st.y, st.r, 0, Math.PI * 2);
      ctx.fill();
    }
  }

  function resize() {
    canvas.width = window.innerWidth;
    canvas.height = window.innerHeight;
    stars = Array.from({ length: 90 }, () => ({
      x: Math.random() * canvas.width,
      y: Math.random() * canvas.height,
      r: Math.random() * 1.4 + 0.3,
      a: Math.random() * 0.7 + 0.2,
      s: Math.random() * 0.25 + 0.05
    }));
    renderFrame(false);
  }

  window.addEventListener('resize', resize);
  resize();

  if (reducedMotion) return;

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
