import test from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import { runInNewContext } from 'node:vm';
const output = fileURLToPath(new URL('../../backend/wwwroot/', import.meta.url));
const script = readFileSync(output + 'sw.js', 'utf8');
const origin = 'https://orbit.example.test';
function harness() {
  const events = new Map(); const stores = new Map(); const network = []; const removed = [];
  let offline = false; let status = 200; let claimed = false; let skipped = false;
  const caches = {
    async open(name) {
      if (!stores.has(name)) stores.set(name, new Map()); const store = stores.get(name);
      return { async addAll(requests) { for (const request of requests) { network.push(request); store.set(new URL(request.url).pathname, new Response(new URL(request.url).pathname)); } }, async match(key) { return store.get(typeof key === 'string' ? key : new URL(key.url).pathname)?.clone(); } };
    },
    async keys() { return [...stores.keys()]; }, async delete(name) { removed.push(name); return stores.delete(name); }
  };
  class ScopedRequest extends Request { constructor(path, options) { super(new URL(path, origin), options); } }
  const self = { location: { origin }, addEventListener(type, fn) { events.set(type, fn); }, clients: { async claim() { claimed = true; } }, async skipWaiting() { skipped = true; } };
  runInNewContext(script, { self, caches, Request: ScopedRequest, Response, URL, fetch: async (request, options) => { network.push({ request, options }); if (offline) throw Error('offline'); return new Response('live data', { status }); } });
  async function fire(type, extras = {}) {
    const promises = []; let response;
    events.get(type)({ ...extras, waitUntil(p) { promises.push(p); }, respondWith(p) { response = p; } });
    await Promise.all(promises); return response ? await response : undefined;
  }
  function request(path, overrides = {}) { return { url: new URL(path, origin).href, method: 'GET', mode: 'navigate', destination: 'document', ...overrides }; }
  return { fire, request, stores, network, removed, setOffline(value) { offline = value; }, setStatus(value) { status = value; }, get claimed() { return claimed; }, get skipped() { return skipped; } };
}
test('manifest and icons support an installed standalone app', () => {
  const manifest = JSON.parse(readFileSync(output + 'manifest.webmanifest', 'utf8'));
  assert.equal(manifest.display, 'standalone'); assert.equal(manifest.scope, '/'); assert.equal(manifest.id, '/'); assert.match(manifest.start_url, /^\/\?source=pwa$/);
  for (const size of [192,512]) assert(manifest.icons.some(i => i.sizes === `${size}x${size}` && i.purpose === 'any'));
  assert(manifest.icons.some(i => i.purpose === 'maskable'));
  for (const icon of manifest.icons) { const png = readFileSync(output + icon.src.slice(1)); const [width,height] = icon.sizes.split('x').map(Number); assert.equal(png.readUInt32BE(16), width); assert.equal(png.readUInt32BE(20), height); }
  const html = readFileSync(output + 'index.html', 'utf8'); assert.match(html, /rel="manifest"/); assert.match(html, /apple-touch-icon/);
  assert(!script.includes('__ORBIT_PWA_VERSION__'));
});
test('install caches only public resources, omits credentials, and does not force updates', async () => {
  const h = harness(); await h.fire('install');
  assert.equal(h.stores.size, 1); assert.equal(h.skipped, false);
  assert(h.network.length >= 2);
  for (const r of h.network) { assert.equal(r.credentials, 'omit'); assert.match(new URL(r.url).pathname, /^\/(offline\.html|icons\/)/); }
  assert(![...h.stores.values()][0].has('/'));
});
test('API, attachments, exports, backups, mutations, and cross-origin traffic are never intercepted', async () => {
  const h = harness(); await h.fire('install'); h.setOffline(true); const calls = h.network.length;
  for (const path of ['/api','/api/auth/me','/api/flows','/api/files/private.pdf','/api/admin/backup','/api/flows/id/export','/__orbit/view','/capture-demo','/capture-demo/detail']) assert.equal(await h.fire('fetch', { request: h.request(path) }), undefined);
  assert.equal(await h.fire('fetch', { request: h.request('/api/flows', { method: 'POST' }) }), undefined);
  assert.equal(await h.fire('fetch', { request: h.request('/', { method: 'POST' }) }), undefined);
  assert.equal(await h.fire('fetch', { request: h.request('https://other.example.test/') }), undefined);
  assert.equal(h.network.length, calls);
});
test('online app navigation always reaches the server and never caches personalized HTML', async () => {
  const h = harness(); await h.fire('install');
  const response = await h.fire('fetch', { request: h.request('/?source=pwa') });
  assert.equal(await response.text(), 'live data'); assert.equal(h.network.at(-1).options.cache, 'no-store');
  assert([...h.stores.values()].every(cache => !cache.has('/') && !cache.has('/?source=pwa')));
});
test('offline navigation receives only the static connection page; iframe contents are not replaced', async () => {
  const h = harness(); await h.fire('install'); h.setOffline(true);
  const response = await h.fire('fetch', { request: h.request('/') }); assert.equal(await response.text(), '/offline.html');
  assert.equal(await h.fire('fetch', { request: h.request('/page', { destination: 'iframe' }) }), undefined);
  assert.equal(await h.fire('fetch', { request: h.request('/assets/app.js', { mode: 'same-origin', destination: 'script' }) }), undefined);
});
test('server failure shows connection guidance and auth failures are preserved', async () => {
  const h = harness(); await h.fire('install'); h.setStatus(503);
  assert.equal(await (await h.fire('fetch', { request: h.request('/') })).text(), '/offline.html');
  h.setStatus(401); assert.equal((await h.fire('fetch', { request: h.request('/') })).status, 401);
});
test('activation only removes this app older public caches, without deleting unrelated data', async () => {
  const h = harness(); await h.fire('install'); h.stores.set('orbit-pwa-public-old-version', new Map()); h.stores.set('another-application-cache', new Map());
  await h.fire('activate'); assert.equal(h.claimed, true); assert.deepEqual(h.removed, ['orbit-pwa-public-old-version']); assert(h.stores.has('another-application-cache'));
});
test('waiting worker activates only on the explicit update message', async () => {
  const h = harness(); await h.fire('message', { data: { type: 'OTHER' } }); assert.equal(h.skipped, false);
  await h.fire('message', { data: { type: 'ORBIT_ACTIVATE_UPDATE' } }); assert.equal(h.skipped, true);
});
test('offline fallback remains meaningful if the public cache has been evicted', async () => {
  const h = harness(); h.setOffline(true);
  const response = await h.fire('fetch', { request: h.request('/') }); assert.equal(response.status, 503); assert.match(await response.text(), /接続/);
});
