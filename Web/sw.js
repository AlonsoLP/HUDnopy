// HUDnopy PWA Service Worker — caches only static public assets while always bypassing /api/*, /ws, /login, and non-GET/cross-origin traffic.
const CACHE_NAME = 'hudnopy-shell-v0.6.0';
const SHELL_ASSETS = ['/styles.css', '/manifest.json', '/icon.svg'];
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
  if (p.startsWith('/api/') || p.startsWith('/ws') || p === '/login') {
    return;
  }

  event.respondWith(
    fetch(req)
      .then(resp => {
        const cc = (resp && resp.headers ? (resp.headers.get('cache-control') || '') : '').toLowerCase();
        if (resp && resp.ok && !resp.redirected && !cc.includes('no-store') && STATIC_CACHEABLE.has(p)) {
          const clone = resp.clone();
          caches.open(CACHE_NAME).then(cache => cache.put(req, clone)).catch(() => {});
        }
        return resp;
      })
      .catch(() => caches.match(req).then(hit => hit || new Response('Offline', { status: 503, headers: { 'Content-Type': 'text/plain' } })))
  );
});
