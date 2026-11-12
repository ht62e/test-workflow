import { useEffect, useRef, useState } from 'react';
import { ArrowLeft, Save, Send, Route } from 'lucide-react';
import type { Directory, Flow, Person, Template } from '../types';
import { localInput } from '../types';
import { api } from '../api';
import { ContentEditor } from '../components/ContentEditor';
import { RouteEditor } from '../components/RouteEditor';
type Draft = Pick<Flow['data'], 'title' | 'contents' | 'route' | 'groupIds' | 'dueAt' | 'forbidSelfApproval' | 'templateId' | 'templateVersion'>;
const fingerprint = (d: Draft) => JSON.stringify({ title: d.title, contents: d.contents.map(c => ({ id: c.id, kind: c.kind, name: c.name, markdown: c.markdown ?? null, fileId: c.fileId ?? null, sourceUrl: c.sourceUrl ?? null, capturedAt: c.capturedAt ? new Date(c.capturedAt).toISOString() : null })), route: d.route, groupIds: d.groupIds, dueAt: d.dueAt ? new Date(d.dueAt).toISOString() : null, forbidSelfApproval: d.forbidSelfApproval, templateId: d.templateId ?? null, templateVersion: d.templateVersion ?? null });
export function Composer({ existing, directory, templates, user, onDone, onBack, registerLeave }: { existing?: Flow; directory: Directory; templates: Template[]; user: Person; onDone: (f: Flow) => void; onBack: () => void; registerLeave?: (handler: () => Promise<void>) => () => void }) {
  const key = `orbit:draft:${user.id}:${existing?.id || 'new'}`;
  const initial: Draft = { title: existing?.data.title || '', contents: existing?.data.contents || [], route: existing?.data.route || [{ id: crypto.randomUUID(), name: '内容照査', kind: 'Review', rule: 'All', targets: [{ kind: 'User', id: user.id }] }], groupIds: existing?.data.groupIds || [], dueAt: existing?.data.dueAt, forbidSelfApproval: existing?.data.forbidSelfApproval || false, templateId: existing?.data.templateId, templateVersion: existing?.data.templateVersion };
  const [cache] = useState(() => { try { return JSON.parse(localStorage.getItem(key) || 'null'); } catch { return null; } });
  const clientDraftId = useRef<string>(cache?.clientDraftId || crypto.randomUUID().replaceAll('-', ''));
  const [conflict, setConflict] = useState<Draft | undefined>(() => existing && cache?.persisted && cache.persisted.version !== existing.version ? cache.value : undefined);
  const [draft, setDraft] = useState<Draft>(() => !conflict && cache?.value && Array.isArray(cache.value.contents) && Array.isArray(cache.value.route) ? cache.value : initial);
  const persisted = useRef<Flow | undefined>(existing);
  const value = useRef(draft); value.current = draft;
  const lastSaved = useRef(fingerprint(initial));
  const inFlight = useRef<Promise<Flow> | null>(null);
  const mounted = useRef(true);
  const [busy, setBusy] = useState(false); const [error, setError] = useState(''); const [status, setStatus] = useState('入力内容を自動保存します'); const blocked = useRef(false);
  useEffect(() => {
    mounted.current = true;
    try { const saved = JSON.parse(localStorage.getItem(key) || 'null'); if (!existing && saved?.persisted) persisted.current = saved.persisted; } catch { /* Server save still works. */ }
    return () => { mounted.current = false; };
  }, []);
  const persist = async (): Promise<Flow> => {
    if (inFlight.current) await inFlight.current;
    if (blocked.current) throw Error('競合があるため自動保存を停止しています。画面を再読み込みしてください。');
    const snapshot = structuredClone(value.current); const text = fingerprint(snapshot);
    if (persisted.current && text === lastSaved.current) return persisted.current;
    const old = persisted.current;
    const request = api<Flow>(old ? `/flows/${old.id}` : '/flows', old ? 'PUT' : 'POST', { ...snapshot, version: old?.version || 0, clientDraftId: clientDraftId.current }); inFlight.current = request;
    try {
      const flow = await request; persisted.current = flow; lastSaved.current = fingerprint(flow.data);
      try { localStorage.setItem(key, JSON.stringify({ value: value.current, persisted: flow, clientDraftId: clientDraftId.current })); } catch { /* The server copy is already durable. */ }
      if (mounted.current) setStatus(`保存済み ${new Date().toLocaleTimeString('ja-JP')}`); return flow;
    } catch (e) { if ((e as Error).message.includes('更新') || (e as Error).message.includes('処理中')) blocked.current = true; throw e; }
    finally { inFlight.current = null; }
  };
  const flush = async () => {
    let flow: Flow;
    for (let attempt = 0; attempt < 3; attempt++) { flow = await persist(); if (fingerprint(value.current) === lastSaved.current) return flow; }
    throw Error('保存中に内容が変わりました。入力を止めて、もう一度保存してください。');
  };
  useEffect(() => { try { localStorage.setItem(key, JSON.stringify({ value: draft, persisted: persisted.current, clientDraftId: clientDraftId.current })); } catch { setStatus('ブラウザー保存ができません。サーバーへ自動保存します'); } }, [draft]);
  useEffect(() => { const timer = window.setInterval(() => { if (busy || blocked.current || inFlight.current || fingerprint(value.current) === lastSaved.current) return; void persist().catch(e => { if (mounted.current) { setError(e.message); setStatus('保存できませんでした。入力はこの画面に残っています'); } }); }, 2000); return () => window.clearInterval(timer); }, [busy]);
  useEffect(() => registerLeave?.(async () => { if (inFlight.current) await inFlight.current; if (fingerprint(value.current) !== lastSaved.current) await flush(); localStorage.removeItem(key); }), []);
  const save = async (submit: boolean) => {
    setBusy(true); setError('');
    try { if (submit && (!draft.title.trim() || !draft.contents.length)) throw Error('タイトルと添付内容を入力してください。'); let f = await flush(); if (submit) f = await api<Flow>(`/flows/${f.id}/actions`, 'POST', { action: 'Submit', comment: '', version: f.version }); localStorage.removeItem(key); onDone(f); }
    catch (e) { setError((e as Error).message); } finally { setBusy(false); }
  };
  const patch = (change: Partial<Draft>) => setDraft(d => ({ ...d, ...change }));
  const back = async () => { setBusy(true); try { if (inFlight.current) await inFlight.current; if (fingerprint(value.current) !== lastSaved.current) await flush(); localStorage.removeItem(key); onBack(); } catch (e) { setError((e as Error).message); } finally { setBusy(false); } };
  return <><button className="back-link" disabled={busy} onClick={() => void back()}><ArrowLeft size={16} />保存してポータルへ戻る</button><div className="page-heading"><div><div className="eyebrow">NEW REQUEST</div><h1>{existing ? '申請内容を編集' : '新しい申請'}</h1><p role="status">{status}</p></div><div className="row"><button disabled={busy} className="secondary" onClick={() => void save(false)}><Save size={16} />下書き保存</button><button disabled={busy} className="primary" onClick={() => void save(true)}><Send size={16} />申請する</button></div></div>{error && <p className="error" role="alert">{error}</p>}
    {conflict && <div className="notice">以前の入力とサーバー側の更新が競合しています。現在はサーバーの内容を表示しています。<button className="secondary" onClick={() => { setDraft(conflict); setConflict(undefined); }}>以前の入力を編集画面へ読み込む</button></div>}
    <fieldset disabled={busy} className="composer-fields"><section className="panel"><div className="section-head"><h2><span className="step-dot">1</span>申請の内容</h2><span className="muted">最大30件 / ファイルは各10MB</span></div><label className="title-label">タイトル<input className="title-input" value={draft.title} maxLength={200} onChange={e => patch({ title: e.target.value })} placeholder="例：新規プロジェクトの実施計画について" /></label><div className="form-grid"><label>対応期限<input type="datetime-local" value={localInput(draft.dueAt)} onChange={e => patch({ dueAt: e.target.value ? new Date(e.target.value).toISOString() : undefined })} /></label><label className="check"><input type="checkbox" checked={draft.forbidSelfApproval} onChange={e => patch({ forbidSelfApproval: e.target.checked })} />自己照査・自己承認を禁止</label></div><label>関連するグループ</label><div className="target-grid">{directory.groups.filter(g => user.isAdmin || g.memberIds.includes(user.id) || g.managerIds?.includes(user.id)).map(g => <label className="check" key={g.id}><input type="checkbox" checked={draft.groupIds.includes(g.id)} onChange={e => patch({ groupIds: e.target.checked ? [...draft.groupIds, g.id] : draft.groupIds.filter(id => id !== g.id) })} />{g.name}{g.forbidSelfApproval ? '（自己承認禁止）' : ''}</label>)}</div><ContentEditor contents={draft.contents} onChange={contents => patch({ contents })} report={setError} /></section>
    <section className="panel"><div className="section-head"><h2><span className="step-dot">2</span>照査・承認ルート</h2><label className="template-select"><Route size={16} /><select aria-label="テンプレートを適用" value={draft.templateId || ''} onChange={e => { const t = templates.find(t => t.id === e.target.value); if (t) patch({ route: structuredClone(t.route), templateId: t.id, templateVersion: t.version, forbidSelfApproval: t.forbidSelfApproval || draft.forbidSelfApproval }); else patch({ templateId: undefined, templateVersion: undefined }); }}><option value="">テンプレートから選ぶ</option>{templates.map(t => <option value={t.id} key={t.id}>{t.name} / 第{t.version}版</option>)}</select></label></div><RouteEditor route={draft.route} onChange={route => patch({ route })} directory={directory} /><p className="muted small">担当グループは申請時の所属で固定されます。再申請は最初のステップから開始します。グループ・テンプレートで自己承認が禁止されている場合は、その設定を優先します。</p></section></fieldset></>;
}
