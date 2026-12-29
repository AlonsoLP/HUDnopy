// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        docs/app.js
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: Interactive MFD simulator, attribute themes, i18n, release resolver, and starfield.
// -----------------------------------------------------------------------------

const MFD_ROTATE_MS = 5500;
const THEME_STORAGE_KEY = 'hudnopy_theme';
const THEME_META_COLORS = {
  amber: '#FF7100',
  cyan: '#00E5FF',
  cobalt: '#2979FF',
  green: '#00E676',
  night: '#FF2E2E'
};

let currentLang = 'en';
let currentTheme = 'amber';
let lastDayTheme = 'amber';
let latestReleaseTag = null;
let latestExeSize = null;
let latestZipSize = null;
let mfdCurrentIndex = 0;
let cachedMfdScreens = null;
let cachedMfdTabs = null;
let mfdTimerId = null;
let mfdHoverPaused = false;
let mfdUserPaused = false;
let simPrivate = false;
let customStatusActive = false;
let macroArmTimerId = null;

const prefersReducedMotion = Boolean(
  window.matchMedia && window.matchMedia('(prefers-reduced-motion: reduce)').matches
);

function getDict() {
  return i18n[currentLang] || i18n.en;
}

function setStatusText(text, isCustom = false) {
  const statusEl = document.getElementById('simStatusMsg');
  if (!statusEl) return;
  statusEl.textContent = text;
  customStatusActive = isCustom;
}

function updateReleaseBadge() {
  const badge = document.getElementById('releaseBadgeText');
  const dict = getDict();
  if (badge) {
    if (latestReleaseTag) {
      const tpl = dict.releaseBadge || 'RELEASE {tag} AVAILABLE · WIN x64 & LINUX';
      badge.textContent = tpl.replace('{tag}', latestReleaseTag.toUpperCase());
    } else {
      badge.textContent = dict.releaseBadgeFallback || 'WINDOWS x64 & LINUX HEADLESS · .NET 10';
    }
  }
  const meta = document.getElementById('releaseMetaInfo');
  if (meta) {
    if (latestReleaseTag && (latestExeSize || latestZipSize)) {
      const tpl = dict.releaseMetaResolved || '{tag} · Setup {exeSize} · Portable {zipSize}';
      meta.textContent = tpl
        .replace('{tag}', latestReleaseTag)
        .replace('{exeSize}', latestExeSize || '—')
        .replace('{zipSize}', latestZipSize || '—');
    } else {
      meta.textContent = dict.releaseMetaFallback || 'v1.3.1 · Windows 10/11 & Linux x64 · GPL-3.0';
    }
  }
}

function updateMfdStatusMessage() {
  if (customStatusActive) return;
  const dict = getDict();
  const key = `mfdStatus${mfdCurrentIndex}`;
  setStatusText(dict[key] || dict.mfdStatus0 || '', false);
}

function applyPrivacyMode() {
  const frame = document.getElementById('hudPreviewFrame');
  const btn = document.getElementById('simPrivacyBtn');
  const dict = getDict();
  if (frame) frame.classList.toggle('is-private', simPrivate);
  if (btn) {
    btn.classList.toggle('is-on', simPrivate);
    btn.setAttribute('aria-pressed', simPrivate ? 'true' : 'false');
  }
  document.querySelectorAll('.sim-redact[data-private-key]').forEach(el => {
    const key = el.getAttribute('data-private-key');
    const normal = el.getAttribute('data-normal-text') || '';
    el.textContent = simPrivate ? (dict[key] || '[HIDDEN]') : normal;
  });
}

function isRotationSuspended() {
  return mfdHoverPaused || mfdUserPaused || prefersReducedMotion || document.hidden;
}

function restartMfdProgressBar() {
  const bar = document.getElementById('mfdProgressBar');
  if (!bar) return;
  bar.classList.remove('is-running');
  if (isRotationSuspended()) return;
  // Force CSS animation restart without touching inline styles
  void bar.offsetWidth;
  bar.classList.add('is-running');
}

function scheduleNextMfd() {
  if (mfdTimerId) clearTimeout(mfdTimerId);
  mfdTimerId = null;
  if (isRotationSuspended()) return;
  mfdTimerId = setTimeout(() => {
    customStatusActive = false;
    switchMfd(mfdCurrentIndex + 1, null, false);
    scheduleNextMfd();
  }, MFD_ROTATE_MS);
}

function updatePauseButton() {
  const btn = document.getElementById('simPauseBtn');
  if (!btn) return;
  btn.classList.toggle('is-on', mfdUserPaused);
  btn.setAttribute('aria-pressed', mfdUserPaused ? 'true' : 'false');
  const icon = btn.querySelector('span');
  if (icon) icon.textContent = mfdUserPaused ? '▶' : '⏸';
  const dict = getDict();
  const label = mfdUserPaused
    ? (dict.simResumeAutoRotate || 'Resume auto-rotation')
    : (dict.simPauseAutoRotate || 'Pause auto-rotation');
  btn.setAttribute('title', label);
  btn.setAttribute('aria-label', label);
}

function switchMfd(index, btn, manual) {
  const screens = cachedMfdScreens || (cachedMfdScreens = document.querySelectorAll('.mfd-screen'));
  const tabs = cachedMfdTabs || (cachedMfdTabs = document.querySelectorAll('.mfd-tab'));
  if (!screens.length) return;
  mfdCurrentIndex = ((index % screens.length) + screens.length) % screens.length;
  screens.forEach((el, i) => el.classList.toggle('active', i === mfdCurrentIndex));
  tabs.forEach((b, i) => {
    const active = btn ? b === btn : i === mfdCurrentIndex;
    b.classList.toggle('active', active);
    b.setAttribute('aria-selected', active ? 'true' : 'false');
    b.setAttribute('tabindex', active ? '0' : '-1');
  });
  if (manual) customStatusActive = false;
  updateMfdStatusMessage();
  restartMfdProgressBar();
  if (manual) scheduleNextMfd();
}

// Attribute-based HUD Theme Switcher (zero inline styles)
function setHudTheme(themeId, persist = true) {
  const normalized = Object.prototype.hasOwnProperty.call(THEME_META_COLORS, themeId) ? themeId : 'amber';
  currentTheme = normalized;
  if (normalized !== 'night') lastDayTheme = normalized;

  document.documentElement.setAttribute('data-theme', normalized);
  const metaTheme = document.querySelector('meta[name="theme-color"]');
  if (metaTheme) metaTheme.setAttribute('content', THEME_META_COLORS[normalized]);

  document.querySelectorAll('.swatch[data-theme-id]').forEach(s => {
    const active = s.getAttribute('data-theme-id') === normalized;
    s.classList.toggle('active', active);
    s.setAttribute('aria-pressed', active ? 'true' : 'false');
  });

  const nightBtn = document.getElementById('simNightBtn');
  if (nightBtn) {
    const isNight = normalized === 'night';
    nightBtn.classList.toggle('is-on', isNight);
    nightBtn.setAttribute('aria-pressed', isNight ? 'true' : 'false');
  }

  if (persist) {
    try { localStorage.setItem(THEME_STORAGE_KEY, normalized); } catch (_) {}
  }
}

(function initThemePersistence() {
  let initialTheme = 'amber';
  try {
    const saved = localStorage.getItem(THEME_STORAGE_KEY);
    if (saved && Object.prototype.hasOwnProperty.call(THEME_META_COLORS, saved)) {
      initialTheme = saved;
    }
  } catch (_) {}
  setHudTheme(initialTheme, false);
})();

(function initUiBindings() {
  document.querySelectorAll('.swatch[data-theme-id]').forEach(btn => {
    btn.addEventListener('click', () => {
      const targetId = btn.getAttribute('data-theme-id') || 'amber';
      const dict = getDict();
      const wasNight = currentTheme === 'night';
      setHudTheme(targetId, true);
      if (targetId === 'night') setStatusText(dict.simNightOn || 'Night Mode active', true);
      else if (wasNight) setStatusText(dict.simNightOff || 'Day palette active', true);
    });
  });

  const langSel = document.getElementById('langSelect');
  if (langSel) {
    langSel.addEventListener('change', () => setLang(langSel.value));
  }

  const privacyBtn = document.getElementById('simPrivacyBtn');
  if (privacyBtn) {
    privacyBtn.addEventListener('click', () => {
      simPrivate = !simPrivate;
      applyPrivacyMode();
      const dict = getDict();
      setStatusText(simPrivate ? dict.simPrivacyOn : dict.simPrivacyOff, true);
    });
  }

  const nightBtn = document.getElementById('simNightBtn');
  if (nightBtn) {
    nightBtn.addEventListener('click', () => {
      const dict = getDict();
      if (currentTheme === 'night') {
        setHudTheme(lastDayTheme || 'amber', true);
        setStatusText(dict.simNightOff, true);
      } else {
        setHudTheme('night', true);
        setStatusText(dict.simNightOn, true);
      }
    });
  }

  const pauseBtn = document.getElementById('simPauseBtn');
  if (pauseBtn) {
    pauseBtn.addEventListener('click', () => {
      mfdUserPaused = !mfdUserPaused;
      updatePauseButton();
      const dict = getDict();
      setStatusText(mfdUserPaused ? dict.simPausedMsg : dict.simResumedMsg, true);
      if (mfdUserPaused) {
        if (mfdTimerId) clearTimeout(mfdTimerId);
        mfdTimerId = null;
        restartMfdProgressBar();
      } else {
        restartMfdProgressBar();
        scheduleNextMfd();
      }
    });
    updatePauseButton();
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

  // Interactive Control Deck Categories
  const deckCats = document.querySelectorAll('.sim-deck-tab[data-deck-cat]');
  deckCats.forEach(btn => {
    btn.addEventListener('click', () => {
      deckCats.forEach(b => {
        const active = b === btn;
        b.classList.toggle('active', active);
        b.setAttribute('aria-pressed', active ? 'true' : 'false');
      });
      const dict = getDict();
      const catLabel = btn.textContent.trim();
      setStatusText((dict.simDeckCatStatus || '{cat}').replace('{cat}', catLabel), true);
    });
  });

  // Interactive Control Deck Action Buttons (with 3s armed double-tap for Escape Macro)
  document.querySelectorAll('.sim-deck-btn[data-deck-action]').forEach(btn => {
    btn.addEventListener('click', () => {
      const action = btn.getAttribute('data-deck-action');
      const dict = getDict();
      const lblEl = btn.querySelector('.sim-deck-lbl');
      const label = lblEl ? lblEl.textContent.trim() : action;

      if (action === 'macro') {
        if (btn.classList.contains('is-armed')) {
          if (macroArmTimerId) clearTimeout(macroArmTimerId);
          macroArmTimerId = null;
          btn.classList.remove('is-armed');
          btn.setAttribute('aria-pressed', 'false');
          setStatusText(dict.simDeckMacroFired, true);
        } else {
          btn.classList.add('is-armed');
          btn.setAttribute('aria-pressed', 'true');
          setStatusText(dict.simDeckMacroArm, true);
          if (macroArmTimerId) clearTimeout(macroArmTimerId);
          macroArmTimerId = setTimeout(() => {
            btn.classList.remove('is-armed');
            btn.setAttribute('aria-pressed', 'false');
            macroArmTimerId = null;
          }, 3000);
        }
        return;
      }

      const engaged = !btn.classList.contains('active-state');
      btn.classList.toggle('active-state', engaged);
      btn.setAttribute('aria-pressed', engaged ? 'true' : 'false');

      if (action === 'gear') {
        const chip = document.getElementById('simChipGear');
        if (chip) chip.classList.toggle('on', engaged);
      } else if (action === 'scoop') {
        const chip = document.getElementById('simChipScoop');
        if (chip) chip.classList.toggle('on', engaged);
      }

      const tpl = engaged ? (dict.simDeckToggledOn || '{label}: ON') : (dict.simDeckToggledOff || '{label}: OFF');
      setStatusText(tpl.replace('{label}', label), true);
    });
  });
})();

(function initMfdAutoRotate() {
  const frame = document.getElementById('hudPreviewFrame');
  if (!frame) return;
  const pauseHover = () => {
    mfdHoverPaused = true;
    if (mfdTimerId) clearTimeout(mfdTimerId);
    mfdTimerId = null;
    restartMfdProgressBar();
  };
  const resumeHover = () => {
    if (frame.matches(':hover') || frame.contains(document.activeElement)) return;
    mfdHoverPaused = false;
    restartMfdProgressBar();
    scheduleNextMfd();
  };
  frame.addEventListener('mouseenter', pauseHover);
  frame.addEventListener('mouseleave', resumeHover);
  frame.addEventListener('focusin', pauseHover);
  frame.addEventListener('focusout', () => {
    requestAnimationFrame(resumeHover);
  });
  document.addEventListener('visibilitychange', () => {
    if (document.hidden) {
      if (mfdTimerId) clearTimeout(mfdTimerId);
      mfdTimerId = null;
      restartMfdProgressBar();
    } else {
      restartMfdProgressBar();
      scheduleNextMfd();
    }
  });
  restartMfdProgressBar();
  scheduleNextMfd();
})();

function setLang(lang, persist = true) {
  const normalized = Object.prototype.hasOwnProperty.call(i18n, lang) ? lang : 'en';
  currentLang = normalized;
  const dict = i18n[normalized] || i18n.en;
  document.documentElement.lang = normalized === 'pt' ? 'pt-BR' : normalized;
  if (dict.pageTitle) document.title = dict.pageTitle;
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
  customStatusActive = false;
  applyPrivacyMode();
  updateReleaseBadge();
  updateMfdStatusMessage();
  updatePauseButton();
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
  const RELEASE_CACHE_KEY = 'hudnopy_latest_release_v2';
  const RELEASE_CACHE_TTL_MS = 15 * 60 * 1000;
  const allowedPrefix = 'https://github.com/AlonsoLP/HUDnopy/releases/download/';
  const allowedReleasePrefix = 'https://github.com/AlonsoLP/HUDnopy/releases/';

  function formatMb(bytes) {
    if (typeof bytes !== 'number' || !Number.isFinite(bytes) || bytes <= 0) return null;
    return `${(bytes / (1024 * 1024)).toFixed(1)} MB`;
  }

  function applyReleaseData(rel) {
    if (!rel || typeof rel.tag_name !== 'string' || !/^v\d+\.\d+\.\d+(?:-[0-9A-Za-z.-]+)?$/.test(rel.tag_name)) return false;
    latestReleaseTag = rel.tag_name;

    if (typeof rel.html_url === 'string' && rel.html_url.startsWith(allowedReleasePrefix)) {
      const btnBottom = document.getElementById('btnDownloadBottom');
      const navChangelog = document.getElementById('navChangelogLink');
      const linkNotes = document.getElementById('linkReleaseNotes');
      if (btnBottom) btnBottom.href = rel.html_url;
      if (navChangelog) navChangelog.href = rel.html_url;
      if (linkNotes) linkNotes.href = rel.html_url;
    }

    if (Array.isArray(rel.assets)) {
      const exe = rel.assets.find(a => a && a.name && a.name.endsWith('-Setup.exe'));
      const zip = rel.assets.find(a => a && a.name && a.name.endsWith('-portable.zip'));
      const sums = rel.assets.find(a => a && a.name && /^SHA256SUMS\.txt$/i.test(a.name));
      const btnSetup = document.getElementById('btnDownloadSetup');
      const btnZip = document.getElementById('btnDownloadZip');
      const linkSums = document.getElementById('linkChecksums');

      if (exe) {
        latestExeSize = formatMb(exe.size);
        if (btnSetup && typeof exe.browser_download_url === 'string' && exe.browser_download_url.startsWith(allowedPrefix)) {
          btnSetup.href = exe.browser_download_url;
        }
      }
      if (zip) {
        latestZipSize = formatMb(zip.size);
        if (btnZip && typeof zip.browser_download_url === 'string' && zip.browser_download_url.startsWith(allowedPrefix)) {
          btnZip.href = zip.browser_download_url;
        }
      }
      if (linkSums && sums && typeof sums.browser_download_url === 'string' && sums.browser_download_url.startsWith(allowedPrefix)) {
        linkSums.href = sums.browser_download_url;
      }
    }

    updateReleaseBadge();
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

// Lightweight Battery-Friendly Cockpit Starfield Canvas (30 FPS cap + responsive density)
(function initStarfield() {
  const canvas = document.getElementById('starfield');
  if (!canvas || !canvas.getContext) return;
  const ctx = canvas.getContext('2d');
  if (!ctx) return;

  const FRAME_INTERVAL_MS = 33; // ~30 FPS cap
  const BUCKET_STYLES = [
    'rgba(242, 245, 250, 0.28)',
    'rgba(242, 245, 250, 0.44)',
    'rgba(242, 245, 250, 0.60)',
    'rgba(242, 245, 250, 0.76)',
    'rgba(242, 245, 250, 0.90)'
  ];
  let cssW = window.innerWidth;
  let cssH = window.innerHeight;
  let starBuckets = [];
  let rafId = null;
  let resizeTimerId = null;
  let lastFrameTs = 0;

  function renderFrame(step) {
    ctx.clearRect(0, 0, cssW, cssH);
    for (let b = 0; b < starBuckets.length; b++) {
      const bucket = starBuckets[b];
      if (!bucket.length) continue;
      ctx.fillStyle = BUCKET_STYLES[b];
      ctx.beginPath();
      for (let i = 0; i < bucket.length; i++) {
        const st = bucket[i];
        if (step) {
          st.y -= st.s;
          if (st.y < 0) st.y = cssH;
        }
        ctx.moveTo(st.x + st.r, st.y);
        ctx.arc(st.x, st.y, st.r, 0, Math.PI * 2);
      }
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
    const starCount = cssW < 640 ? 40 : 90;
    starBuckets = BUCKET_STYLES.map(() => []);
    for (let i = 0; i < starCount; i++) {
      const b = Math.floor(Math.random() * BUCKET_STYLES.length);
      starBuckets[b].push({
        x: Math.random() * cssW,
        y: Math.random() * cssH,
        r: Math.random() * 1.4 + 0.3,
        s: Math.random() * 0.38 + 0.08
      });
    }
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

  function draw(now) {
    if (document.hidden) {
      rafId = null;
      return;
    }
    if ((now - lastFrameTs) >= FRAME_INTERVAL_MS) {
      lastFrameTs = now;
      renderFrame(true);
    }
    rafId = requestAnimationFrame(draw);
  }

  document.addEventListener('visibilitychange', () => {
    if (!document.hidden && rafId === null) {
      lastFrameTs = 0;
      rafId = requestAnimationFrame(draw);
    }
  });

  rafId = requestAnimationFrame(draw);
})();
