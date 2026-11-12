import { useEffect, useState } from 'react';
import { ArrowLeft, ArrowRight, ArrowUpRight, FileText, LoaderCircle, RefreshCw, X } from 'lucide-react';
import { api } from '../api';
import type { Directory, Flow } from '../types';
import { date, kinds, statuses } from '../types';
import { ContentView } from './ContentEditor';

export function RequestPreview({ selected, items, directory, select, open, close }: {
  selected?: Flow; items: Flow[]; directory: Directory; select: (id: string) => void; open: (flow: Flow) => void; close: () => void;
}) {
  const [loaded, setLoaded] = useState<Flow>();
  const [error, setError] = useState('');
  const [loading, setLoading] = useState(false);
  const [attachment, setAttachment] = useState('');
  const [reload, setReload] = useState(0);
  useEffect(() => {
    let current = true;
    setLoaded(undefined); setAttachment(''); setError('');
    if (!selected) { setLoading(false); return; }
    setLoading(true);
    api<Flow>(`/flows/${selected.id}`).then(flow => { if (current) { setLoaded(flow); setAttachment(flow.data.contents[0]?.id || ''); } })
      .catch(e => { if (current) setError(e.message); }).finally(() => { if (current) setLoading(false); });
    return () => { current = false; };
  }, [selected?.id, selected?.version, reload]);
  // Never display the previous request while the user switches rows or filtering removes it.
  const flow = loaded?.id === selected?.id ? loaded : undefined;
  const index = items.findIndex(f => f.id === selected?.id);
  const item = flow?.data.contents.find(c => c.id === attachment) || flow?.data.contents[0];
  const run = flow?.data.runs[flow.data.currentStage];
  const name = (id: string) => directory.people.find(p => p.id === id)?.name || id;
  return <aside className="request-preview" aria-label="申請プレビュー">
    <header className="request-preview-toolbar"><strong><FileText size={16} />プレビュー</strong><div className="row"><span className="muted small" aria-live="polite">{index < 0 ? 0 : index + 1} / {items.length}</span><button className="icon-button" aria-label="前の申請をプレビュー" disabled={index <= 0} onClick={() => select(items[index - 1].id)}><ArrowLeft size={16} /></button><button className="icon-button" aria-label="次の申請をプレビュー" disabled={index < 0 || index >= items.length - 1} onClick={() => select(items[index + 1].id)}><ArrowRight size={16} /></button><button className="icon-button" aria-label="プレビューを更新" disabled={!selected || loading} onClick={() => setReload(r => r + 1)}><RefreshCw size={15} /></button><button className="icon-button" aria-label="プレビューを閉じる" onClick={close}><X size={17} /></button></div></header>
    {!selected && <div className="preview-placeholder"><FileText size={32} /><h3>プレビューする申請がありません</h3><p>一覧の絞り込み条件を変更してください。</p></div>}
    {loading && <div className="preview-placeholder" role="status"><LoaderCircle size={25} className="spin" /><p>内容を読み込んでいます…</p></div>}
    {error && <div className="preview-error"><p className="error" role="alert">{error}</p><button className="secondary" onClick={() => setReload(r => r + 1)}>再読み込み</button></div>}
    {flow && !loading && !error && <><div className="request-preview-summary"><div className="section-head"><span className={`status ${flow.data.status}`}>{statuses[flow.data.status]}</span><button className="quiet" onClick={() => open(flow)}>詳細画面へ<ArrowUpRight size={15} /></button></div><h3>{flow.data.title || '無題の申請'}</h3><p>{name(flow.ownerId)} · {date(flow.updatedAt)} 更新</p>{run && flow.data.status === 'Pending' && <p>現在：{kinds[run.definition.kind]} / {run.definition.name}</p>}{flow.data.dueAt && <p>対応期限：{date(flow.data.dueAt)}</p>}</div>
      {flow.data.contents.length > 0 ? <><label className="preview-attachment-picker">添付内容（{flow.data.contents.length}件）<select value={item?.id || ''} onChange={e => setAttachment(e.target.value)}>{flow.data.contents.map((c, i) => <option value={c.id} key={c.id}>{i + 1}. {c.name || '無題の添付'} / {c.kind === 'Markdown' ? '文書' : c.kind === 'Pdf' ? 'PDF' : 'Web画像'}</option>)}</select></label><div className="request-preview-body" key={`${flow.id}:${item?.id}`} role="region" aria-label={item ? `${item.name}のプレビュー` : '添付プレビュー'} tabIndex={0}>{item && <ContentView item={item} />}</div></> : <div className="preview-placeholder"><p>添付はありません。</p></div>}
    </>}
  </aside>;
}
