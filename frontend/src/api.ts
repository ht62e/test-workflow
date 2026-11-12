let token = '';
let pendingWrites = 0;
const idle = new Set<() => void>();
export function waitForApiWrites(timeoutMs = 20000): Promise<void> {
  if (!pendingWrites) return Promise.resolve();
  return new Promise((resolve, reject) => {
    const done = () => { window.clearTimeout(timeout); idle.delete(done); resolve(); };
    const timeout = window.setTimeout(() => { idle.delete(done); reject(Error('処理中の操作があります。完了してから更新してください。')); }, timeoutMs);
    idle.add(done);
  });
}
export async function refreshCsrf() { const r = await fetch('/api/auth/csrf', { credentials: 'same-origin' }); token = (await r.json()).token; }
export async function api<T>(url: string, method = 'GET', data?: unknown): Promise<T> {
  const write = method !== 'GET'; if (write) pendingWrites++;
  try {
  if (method !== 'GET' && !token) await refreshCsrf();
  const form = data instanceof FormData;
  const response = await fetch('/api' + url, { method, credentials: 'same-origin', headers: { ...(data && !form ? { 'Content-Type': 'application/json' } : {}), ...(method !== 'GET' ? { 'X-CSRF-TOKEN': token } : {}) }, body: data ? (form ? data : JSON.stringify(data)) : undefined });
  if (!response.ok) { if (response.status === 401 && url !== '/auth/login') window.dispatchEvent(new Event('orbit:unauthorized')); const error = await response.json().catch(() => ({})); throw new Error(error.error || `リクエストに失敗しました (${response.status})`); }
  return response.status === 204 ? undefined as T : await response.json();
  } finally { if (write && --pendingWrites === 0) idle.forEach(done => done()); }
}
export async function upload(file: File) { const f = new FormData(); f.append('file', file); return api<{ id: string; name: string }>('/files', 'POST', f); }
