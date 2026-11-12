/* Only public, non-personal offline resources belong in this cache. */
const VERSION = '__ORBIT_PWA_VERSION__';
const CACHE_PREFIX = 'orbit-pwa-public-';
const CACHE_NAME = CACHE_PREFIX + VERSION;
const PUBLIC_FILES = ['/offline.html', '/icons/orbit.svg', '/icons/icon-192.png', '/icons/icon-512.png', '/icons/maskable-512.png', '/icons/apple-touch-icon.png'];

self.addEventListener('install', event => {
  event.waitUntil((async () => {
    const cache = await caches.open(CACHE_NAME);
    await cache.addAll(PUBLIC_FILES.map(path => new Request(path, { credentials: 'omit', cache: 'reload' })));
    // A new version waits until the user chooses to update or closes all old clients.
  })());
});
self.addEventListener('activate', event => {
  event.waitUntil((async () => {
    for (const name of await caches.keys()) if (name.startsWith(CACHE_PREFIX) && name !== CACHE_NAME) await caches.delete(name);
    await self.clients.claim();
  })());
});
self.addEventListener('message', event => {
  if (event.data?.type === 'ORBIT_ACTIVATE_UPDATE') event.waitUntil(self.skipWaiting());
});
async function offline() {
  const cache = await caches.open(CACHE_NAME);
  return await cache.match('/offline.html') || new Response('接続を確認してから開き直してください。', { status: 503, headers: { 'Content-Type': 'text/plain; charset=utf-8', 'Cache-Control': 'no-store' } });
}
self.addEventListener('fetch', event => {
  const request = event.request; const url = new URL(request.url);
  if (request.method !== 'GET' || url.origin !== self.location.origin) return;
  // API, attachments, export/backup, and capture pages must never receive cached pages.
  if (url.pathname === '/api' || url.pathname.startsWith('/api/') || url.pathname.startsWith('/__orbit/') || url.pathname === '/capture-demo' || url.pathname.startsWith('/capture-demo/')) return;
  if (PUBLIC_FILES.includes(url.pathname) && !url.search) {
    event.respondWith((async () => { const cache = await caches.open(CACHE_NAME); return await cache.match(url.pathname) || fetch(request); })());
    return;
  }
  // Top-level app navigations only: never substitute an offline page inside an iframe.
  if (request.mode === 'navigate' && request.destination === 'document') {
    event.respondWith((async () => {
      try { const response = await fetch(request, { cache: 'no-store' }); return response.status >= 500 ? offline() : response; }
      catch { return offline(); }
    })());
  }
});
