import { useEffect, useState } from 'react';
import { api } from '../api';
import type { Flow, Notice } from '../types';
import { date } from '../types';
export function NotificationPanel({ open, changed }: { open: (f: Flow) => void; changed?: () => void }) {
  const [items, setItems] = useState<Notice[]>([]); const [error, setError] = useState('');
  const load = () => api<Notice[]>('/notifications').then(setItems).catch(e => setError(e.message));
  useEffect(() => { void load(); const timer = window.setInterval(() => void load(), 30000); return () => window.clearInterval(timer); }, []);
  return <><div className="page-heading"><div><div className="eyebrow">NOTIFICATIONS</div><h1>通知</h1><p>処理の依頼、コメント、差し戻しや期限の確認。</p></div><button className="secondary" onClick={() => void load()}>更新</button></div>{error && <p className="error" role="alert">{error}</p>}<section className="panel">{!items.length && <p className="muted">通知はありません。</p>}{items.map(n => <div className={`notification-row ${n.read ? '' : 'unread'}`} key={n.id}><div><strong>{n.title || '無題の申請'}</strong><p>{n.message}</p><small>{date(n.at)}</small></div><div className="row">{!n.read && <button className="quiet" onClick={async () => { try { await api(`/notifications/${encodeURIComponent(n.id)}/read`, 'POST'); await load(); changed?.(); } catch (e) { setError((e as Error).message); } }}>既読にする</button>}<button className="secondary" onClick={async () => { try { const f = await api<Flow>(`/flows/${n.flowId}`); await api(`/notifications/${encodeURIComponent(n.id)}/read`, 'POST'); changed?.(); open(f); } catch (e) { setError((e as Error).message); } }}>申請を開く</button></div></div>)}</section></>;
}
