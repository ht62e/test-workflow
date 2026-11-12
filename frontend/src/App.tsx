import { useEffect, useRef, useState } from 'react';
import { LayoutDashboard, Route, Settings2, LogOut, ChevronRight, ArrowUpRight, ShieldCheck, LoaderCircle, RefreshCw, Bell, Users, Trash2 } from 'lucide-react';
import { api, refreshCsrf } from './api';
import { setPwaReloadGuard } from './pwa';
import type { Directory, Flow, Person, Template, Notice, Group } from './types';
import { Portal } from './pages/Portal';
import { Composer } from './pages/Composer';
import { Detail } from './pages/Detail';
import { DetailTools } from './components/DetailTools';
import { NotificationPanel } from './components/NotificationPanel';
import { Templates } from './pages/Templates';
import { Admin } from './pages/Admin';
import { WorkspaceSettings } from './pages/WorkspaceSettings';
import { Trash } from './pages/Trash';
function Brand() { return <div className="brand"><span className="brand-mark"><span /></span><strong>orbit<span>WORKFLOW</span></strong></div>; }
export default function App() {
  const leave = useRef<(() => Promise<void>) | null>(null);
  useEffect(() => setPwaReloadGuard(async () => { await leave.current?.(); }), []);
  const registerLeave = (handler: () => Promise<void>) => { leave.current = handler; return () => { if (leave.current === handler) leave.current = null; }; };
  const [user, setUser] = useState<Person | null>(null); const [loading, setLoading] = useState(true); const [page, setPage] = useState('portal'); const [directory, setDirectory] = useState<Directory>({ people: [], groups: [] }); const [flows, setFlows] = useState<Flow[]>([]); const [templates, setTemplates] = useState<Template[]>([]); const [selected, setSelected] = useState<Flow>(); const [error, setError] = useState(''); const [login, setLogin] = useState(''); const [password, setPassword] = useState(''); const [busy, setBusy] = useState(false); const [unread, setUnread] = useState(0);
  const notices = async () => setUnread((await api<Notice[]>('/notifications')).filter(n => !n.read).length);
  const reload = async () => {
    const [d, groups, f, t] = await Promise.all([api<Directory>('/directory'), api<Group[]>('/groups'), api<Flow[]>('/flows'), api<Template[]>('/templates')]);
    setDirectory({ ...d, groups }); setFlows(f); setTemplates(t); await notices();
  };
  useEffect(() => { api<Person>('/auth/me').then(async u => { setUser(u); await refreshCsrf(); await reload(); }).catch(() => setUser(null)).finally(() => setLoading(false)); }, []);
  useEffect(() => { const expired = () => { setUser(null); setSelected(undefined); setPage('portal'); setFlows([]); }; window.addEventListener('orbit:unauthorized', expired); return () => window.removeEventListener('orbit:unauthorized', expired); }, []);
  useEffect(() => { if (!user) return; const timer = window.setInterval(() => void notices().catch(() => {}), 30000); return () => window.clearInterval(timer); }, [user]);
  const open = async (f: Flow) => { try { setSelected(await api<Flow>(`/flows/${f.id}`)); setPage('detail'); } catch (e) { setError((e as Error).message); } };
  const updated = (f: Flow) => { setSelected(f); setFlows(old => [f, ...old.filter(x => x.id !== f.id)]); setPage('detail'); void notices().catch(() => {}); };
  const logout = async () => {
    try { await leave.current?.(); await api('/auth/logout', 'POST'); await refreshCsrf(); if (user) for (const key of Object.keys(localStorage)) if (key.startsWith(`orbit:draft:${user.id}:`)) localStorage.removeItem(key); setUser(null); setPassword(''); setPage('portal'); setFlows([]); }
    catch (e) { setError((e as Error).message); }
  };
  const navigate = async (next: string) => { setError(''); try { if (page === 'compose') { await leave.current?.(); await reload(); } setPage(next); } catch (e) { setError((e as Error).message); } };
  if (loading) return <div className="loading"><LoaderCircle className="spin" />ワークスペースを読み込んでいます…</div>;
  if (!user) return <div className="login-page"><div className="login-story"><Brand /><div><div className="eyebrow">A CLEAR PATH FOR EVERY DECISION</div><h1>つながる確認。<br />進んでいく仕事。</h1><p>照査・承認・回覧を、もっと自然に。<br />チームの意思決定を支えるワークスペース。</p></div><small>ORBIT / INTERNAL WORKSPACE</small></div><main className="login-form"><div className="eyebrow">WELCOME BACK</div><h2>ワークスペースにログイン</h2><p className="muted">社内アカウントでログインしてください。</p><form onSubmit={async e => { e.preventDefault(); setBusy(true); setError(''); try { const u = await api<Person>('/auth/login', 'POST', { login, password }); await refreshCsrf(); await reload(); setUser(u); setPassword(''); } catch (e) { setError((e as Error).message); } finally { setBusy(false); } }}><label>ユーザーID<input required autoComplete="username" value={login} onChange={e => setLogin(e.target.value)} placeholder="社内のログインID" /></label><label>パスワード<input required autoComplete="current-password" type="password" value={password} onChange={e => setPassword(e.target.value)} placeholder="パスワードを入力" /></label>{error && <p className="error" role="alert">{error}</p>}<button className="primary full" disabled={busy}>{busy ? '認証しています…' : 'ログイン'}<ArrowUpRight size={17} /></button></form><div className="secure-note"><ShieldCheck size={15} />社内ディレクトリ認証 / 管理者アカウント</div></main></div>;
  const nav = [{ id: 'portal', title: 'ワークスペース', icon: LayoutDashboard }, { id: 'notifications', title: '通知', icon: Bell }, { id: 'templates', title: 'ルートテンプレート', icon: Route }, { id: 'settings', title: 'グループ・個人設定', icon: Users }, { id: 'trash', title: 'ごみ箱', icon: Trash2 }, ...(user.isAdmin ? [{ id: 'admin', title: 'システム管理', icon: Settings2 }] : [])];
  return <div className="app-shell"><aside className="sidebar"><Brand /><div className="workspace-tag"><span className="workspace-icon">W</span><span>社内ワークスペース<small>INTERNAL WORKSPACE</small></span><ChevronRight size={14} /></div><div className="nav-label">WORKSPACE</div><nav>{nav.map(n => <button key={n.id} className={(page === n.id || (n.id === 'portal' && ['detail', 'compose'].includes(page))) ? 'active' : ''} onClick={() => void navigate(n.id)}><n.icon size={19} />{n.title}{n.id === 'notifications' && unread > 0 && <span className="nav-badge">{unread}</span>}</button>)}</nav><div className="sidebar-bottom"><div className="profile"><span className="avatar">{user.name[0]}</span><div><strong>{user.name}</strong><small>{user.isAdmin ? '管理者' : 'メンバー'}</small></div><button className="icon-button" aria-label="ログアウト" onClick={logout}><LogOut size={16} /></button></div></div></aside>
    <div className="main-shell"><header className="topbar"><div>ワークスペース<ChevronRight size={13} /><span>{nav.find(n => n.id === page)?.title || (page === 'compose' ? '申請を作成' : '申請の詳細')}</span></div><div><button className="quiet" aria-label={`未読通知 ${unread}件`} onClick={() => void navigate('notifications')}><Bell size={16} />{unread || ''}</button><button className="icon-button" aria-label="再読み込み" onClick={async () => { try { await reload(); if (selected) setSelected(await api<Flow>(`/flows/${selected.id}`)); } catch (e) { setError((e as Error).message); } }}><RefreshCw size={16} /></button><span className="avatar small-avatar">{user.name[0]}</span></div></header>
    <main className="main-content">{error && <p className="error" role="alert">{error}</p>}
      {page === 'portal' && <Portal flows={flows} user={user} directory={directory} open={open} create={() => { setSelected(undefined); setPage('compose'); }} />}
      {page === 'compose' && <Composer key={selected?.id || 'new'} existing={selected} directory={directory} templates={templates} user={user} onDone={updated} registerLeave={registerLeave} onBack={() => { void reload(); setPage('portal'); }} />}
      {page === 'detail' && selected && <><Detail key={selected.id} flow={selected} user={user} directory={directory} onUpdate={updated} onEdit={() => setPage('compose')} onBack={() => setPage('portal')} /><DetailTools key={'tools-' + selected.id} flow={selected} user={user} directory={directory} onUpdate={updated} onCopy={f => { setSelected(f); setPage('compose'); void reload(); }} onRemoved={() => { setSelected(undefined); setPage('portal'); void reload(); }} /></>}
      {page === 'notifications' && <NotificationPanel open={updated} changed={() => void notices()} />}
      {page === 'templates' && <Templates templates={templates} user={user} directory={directory} reload={reload} />}
      {page === 'settings' && <WorkspaceSettings user={user} directory={directory} reload={reload} />}
      {page === 'trash' && <Trash restored={reload} />}
      {page === 'admin' && user.isAdmin && <Admin directory={directory} reload={reload} signedOut={() => { setUser(null); setPage('portal'); }} />}
      <footer>ORBIT WORKFLOW<span>Every decision, a step forward.</span></footer>
    </main></div></div>;
}
