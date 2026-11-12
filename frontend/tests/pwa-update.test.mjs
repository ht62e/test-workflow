import test from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';
import { fileURLToPath } from 'node:url';
import { runInNewContext } from 'node:vm';
import ts from 'typescript';
const root = fileURLToPath(new URL('../src/', import.meta.url));
const tick = () => new Promise(resolve => setImmediate(resolve));
function load(path, globals, imports = {}) {
  const source = readFileSync(root + path, 'utf8').replace('import.meta.env.PROD', 'true');
  const javascript = ts.transpileModule(source, { compilerOptions: { module: ts.ModuleKind.CommonJS, target: ts.ScriptTarget.ES2022 } }).outputText;
  const exports = {};
  runInNewContext(javascript, { exports, require(name) { if (!(name in imports)) throw Error('Unexpected import ' + name); return imports[name]; }, ...globals });
  return exports;
}
async function harness() {
  const windowEvents = new Map(); const workerEvents = new Map(); const requests = []; const messages = [];
  let reloads = 0;
  const window = { isSecureContext: true, matchMedia: () => ({ matches: false, addEventListener() {} }), addEventListener(name, fn) { windowEvents.set(name, fn); }, dispatchEvent() {}, setTimeout, clearTimeout, location: { reload() { reloads++; } } };
  const waiting = { postMessage(message) { messages.push(message); } };
  const registration = { waiting, addEventListener() {}, update: async () => {} };
  const serviceWorker = { controller: {}, register: async () => registration, addEventListener(name, fn) { if (!workerEvents.has(name)) workerEvents.set(name, new Set()); workerEvents.get(name).add(fn); }, removeEventListener(name, fn) { workerEvents.get(name)?.delete(fn); } };
  const api = load('api.ts', { window, Event, FormData, fetch: async (url, options) => { if (url === '/api/auth/csrf') return Response.json({ token: 'test' }); return new Promise((resolve,reject) => requests.push({ url, options, resolve, reject })); } });
  const pwa = load('pwa.ts', { window, navigator: { onLine: true, serviceWorker }, document: { addEventListener() {}, visibilityState: 'visible' } }, { './api': api });
  pwa.startPwa(); await tick();
  return { api, pwa, requests, messages, windowEvents, activate() { registration.waiting = null; for (const fn of [...workerEvents.get('controllerchange')]) fn(); }, get reloads() { return reloads; } };
}
test('update waits for draft guard, all outstanding writes, and worker activation before reloading', async () => {
  const h = await harness(); let guarded = false;
  h.pwa.setPwaReloadGuard(async () => { guarded = true; });
  const writing = h.api.api('/flows/test/actions', 'POST', { action: 'Accept' }); await tick();
  const updating = h.pwa.applyPwaUpdate(); await tick();
  assert.equal(guarded, true); assert.equal(h.messages.length, 0); assert.equal(h.reloads, 0);
  h.requests[0].resolve(new Response(null, { status: 204 })); await writing; await tick();
  assert.equal(h.messages[0].type, 'ORBIT_ACTIVATE_UPDATE'); assert.equal(h.reloads, 0);
  h.activate(); await updating; assert.equal(h.reloads, 1);
});
test('draft conflict stops update and leaves the current screen intact', async () => {
  const h = await harness(); h.pwa.setPwaReloadGuard(async () => { throw Error('draft conflict'); });
  await assert.rejects(h.pwa.applyPwaUpdate(), /draft conflict/); assert.equal(h.messages.length, 0); assert.equal(h.reloads, 0);
});
test('failed API requests release the update wait and timeouts do not leave stale waiters', async () => {
  const h = await harness(); const writing = h.api.api('/flows', 'POST', {}); await tick();
  await assert.rejects(h.api.waitForApiWrites(5), /処理中/);
  h.requests[0].reject(Error('network failed')); await assert.rejects(writing, /network failed/);
  await h.api.waitForApiWrites(5);
  const updating = h.pwa.applyPwaUpdate(); await tick(); assert.equal(h.messages.length, 1); h.activate(); await updating;
});
test('obsolete component cleanup cannot remove a newer draft save guard', async () => {
  const h = await harness(); let actual = '';
  const oldCleanup = h.pwa.setPwaReloadGuard(async () => { actual = 'old'; });
  h.pwa.setPwaReloadGuard(async () => { actual = 'new'; }); oldCleanup();
  const updating = h.pwa.applyPwaUpdate(); await tick(); assert.equal(actual, 'new'); h.activate(); await updating;
});
test('installation prompt is deferred until user action and installed state follows browser event', async () => {
  const h = await harness(); let prompts = 0; let prevented = false;
  h.windowEvents.get('beforeinstallprompt')({ preventDefault() { prevented = true; }, prompt: async () => { prompts++; }, userChoice: Promise.resolve({ outcome: 'accepted' }) });
  assert.equal(prevented, true); assert.equal(h.pwa.getPwaState().installReady, true); assert.equal(prompts, 0);
  await h.pwa.installPwa(); assert.equal(prompts, 1); assert.equal(h.pwa.getPwaState().installReady, false);
  h.windowEvents.get('appinstalled')(); assert.equal(h.pwa.getPwaState().installed, true);
});
