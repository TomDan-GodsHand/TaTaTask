const CACHE_NAME = 'tatatask-static-v1';
const STATIC_PREFIXES = [
  '/pwa-icon-192.png',
  '/pwa-icon-512.png',
  '/favicon.png',
  '/manifest.webmanifest',
  '/img/'
];

self.addEventListener('install', () => {
  self.skipWaiting();
});

self.addEventListener('activate', (event) => {
  event.waitUntil(
    caches.keys().then((keys) =>
      Promise.all(keys.filter((k) => k !== CACHE_NAME).map((k) => caches.delete(k)))
    ).then(() => self.clients.claim())
  );
});

self.addEventListener('fetch', (event) => {
  const req = event.request;
  if (req.method !== 'GET') return;

  const url = new URL(req.url);
  if (url.origin !== self.location.origin) return;

  // Never intercept dynamic Blazor / API / SignalR / MCP traffic
  if (
    url.pathname.startsWith('/api/') ||
    url.pathname.startsWith('/_blazor') ||
    url.pathname.startsWith('/hubs/') ||
    url.pathname.startsWith('/mcp') ||
    url.pathname.startsWith('/openapi') ||
    url.pathname === '/sw.js'
  ) {
    return;
  }

  const isStaticAsset = STATIC_PREFIXES.some((p) => url.pathname.startsWith(p));
  if (!isStaticAsset) return;

  event.respondWith(
    caches.open(CACHE_NAME).then((cache) =>
      cache.match(req).then((cached) => {
        const networkFetch = fetch(req)
          .then((res) => {
            if (res && res.ok) {
              cache.put(req, res.clone());
            }
            return res;
          })
          .catch(() => cached);
        return cached || networkFetch;
      })
    )
  );
});
