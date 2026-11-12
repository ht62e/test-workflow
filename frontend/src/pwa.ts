import { waitForApiWrites } from './api';

type InstallEvent = Event & { prompt: () => Promise<void>; userChoice: Promise<{ outcome: 'accepted' | 'dismissed' }> };
export type PwaState = { online: boolean; installed: boolean; installReady: boolean; updateReady: boolean; error: string };
const media = window.matchMedia('(display-mode: standalone)');
let state: PwaState = { online: navigator.onLine, installed: media.matches || Boolean((navigator as Navigator & { standalone?: boolean }).standalone), installReady: false, updateReady: false, error: '' };
let installEvent: InstallEvent | null = null;
let registration: ServiceWorkerRegistration | undefined;
let started = false;
let reloadGuard: (() => Promise<void>) | undefined;
const subscribers = new Set<() => void>();
function update(change: Partial<PwaState>) { state = { ...state, ...change }; subscribers.forEach(fn => fn()); }
export const getPwaState = () => state;
export function subscribePwa(fn: () => void) { subscribers.add(fn); return () => { subscribers.delete(fn); }; }
export function setPwaReloadGuard(guard: () => Promise<void>) { reloadGuard = guard; return () => { if (reloadGuard === guard) reloadGuard = undefined; }; }
function detectWaiting() { update({ updateReady: Boolean(registration?.waiting && navigator.serviceWorker.controller) }); }
export function startPwa() {
  if (started) return;
  started = true;
  window.addEventListener('online', () => { update({ online: true }); void registration?.update().catch(() => {}); });
  window.addEventListener('offline', () => update({ online: false }));
  media.addEventListener('change', event => update({ installed: event.matches }));
  window.addEventListener('beforeinstallprompt', event => { event.preventDefault(); installEvent = event as InstallEvent; update({ installReady: true }); });
  window.addEventListener('appinstalled', () => { installEvent = null; update({ installed: true, installReady: false }); });
  if (!import.meta.env.PROD || !window.isSecureContext || !('serviceWorker' in navigator)) return;
  navigator.serviceWorker.addEventListener('controllerchange', detectWaiting);
  void navigator.serviceWorker.register('/sw.js', { scope: '/', updateViaCache: 'none' }).then(result => {
    registration = result; detectWaiting();
    result.addEventListener('updatefound', () => { const worker = result.installing; worker?.addEventListener('statechange', () => { if (worker.state === 'installed') detectWaiting(); }); });
    document.addEventListener('visibilitychange', () => { if (document.visibilityState === 'visible' && navigator.onLine) void result.update().catch(() => {}); });
  }).catch(() => update({ error: 'アプリ機能を準備できませんでした。通常のブラウザー表示は利用できます。' }));
}
export async function installPwa() {
  const event = installEvent;
  if (!event) return;
  installEvent = null; update({ installReady: false });
  await event.prompt(); await event.userChoice;
}
export async function applyPwaUpdate() {
  await reloadGuard?.();
  await waitForApiWrites();
  const worker = registration?.waiting;
  if (!worker) throw Error('更新の準備状態が変わりました。画面を開き直してください。');
  await new Promise<void>((resolve, reject) => {
    const complete = () => { window.clearTimeout(timeout); navigator.serviceWorker.removeEventListener('controllerchange', complete); resolve(); };
    const timeout = window.setTimeout(() => { navigator.serviceWorker.removeEventListener('controllerchange', complete); reject(Error('更新の準備に時間がかかっています。接続を確認して、もう一度お試しください。')); }, 15000);
    navigator.serviceWorker.addEventListener('controllerchange', complete);
    worker.postMessage({ type: 'ORBIT_ACTIVATE_UPDATE' });
  });
  window.location.reload();
}
