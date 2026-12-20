// -----------------------------------------------------------------------------
// Project:     HUDnopy — Elite Dangerous Telemetry HUD & Copilot
// File:        Web/sw.js
// Author:      AlonsoLP
// Copyright:   Copyright (c) 2026 AlonsoLP
// License:     GPL-3.0-only (see LICENSE file in the repository root)
// Description: PWA Service Worker caching only static public icon assets
//              while passing through /api/*, /ws, /login, HTML, CSS, and JS.
// -----------------------------------------------------------------------------

const CACHE_NAME = 'hudnopy-shell-v2';
const SHELL_ASSETS = ['/icon.svg', '/icon-192.png', '/icon-512.png', '/apple-touch-icon.png'];
const STATIC_CACHEABLE = new Set(SHELL_ASSETS);

self.addEventListener('install', event => {
  event.waitUntil(
    caches.open(CACHE_NAME).then(cache => cache.addAll(SHELL_ASSETS)).catch(() => {})
  );
  self.skipWaiting();
});

self.addEventListener('activate', event => {
  event.waitUntil(
    caches.keys()
      .then(keys => Promise.all(keys.filter(k => k !== CACHE_NAME).map(k => caches.delete(k))))
      .then(() => self.clients.claim())
  );
});

self.addEventListener('fetch', event => {
  const req = event.request;
  if (req.method !== 'GET') return;
  const url = new URL(req.url);
  if (url.origin !== self.location.origin) return;

  const p = url.pathname.toLowerCase();
  if (!STATIC_CACHEABLE.has(p)) {
    return;
  }

  event.respondWith(
    caches.open(CACHE_NAME).then(cache =>
      cache.match(p).then(cached => {
        const networkFetch = fetch(req)
          .then(resp => {
            const cc = (resp && resp.headers ? (resp.headers.get('cache-control') || '') : '').toLowerCase();
            if (resp && resp.ok && !resp.redirected && !cc.includes('no-store')) {
              const clone = resp.clone();
              event.waitUntil(cache.put(p, clone).catch(() => {}));
            }
            return resp;
          })
          .catch(() => cached || new Response('', { status: 503, headers: { 'Content-Type': 'text/plain; charset=utf-8' } }));
        if (cached) {
          event.waitUntil(networkFetch.catch(() => {}));
          return cached;
        }
        return networkFetch;
      })
    )
  );
});
