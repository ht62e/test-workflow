import { useState } from 'react';
import ReactMarkdown from 'react-markdown';
import { FileText, FileUp, Trash2, Eye, Pencil, ExternalLink } from 'lucide-react';
import { upload } from '../api';
import type { Content } from '../types';
export function ContentView({ item }: { item: Content }) {
  if (item.kind === 'Markdown') return <div className="markdown"><ReactMarkdown>{item.markdown || ''}</ReactMarkdown></div>;
  return <><iframe className="pdf-preview" title={item.name} src={`/api/files/${item.fileId}`} /><a className="file-link" target="_blank" rel="noreferrer" href={`/api/files/${item.fileId}`}>PDFを別タブで開く<ExternalLink size={14} /></a></>;
}
export function ContentEditor({ contents, onChange, report }: { contents: Content[]; onChange: (c: Content[]) => void; report: (s: string) => void }) {
  const [preview, setPreview] = useState<string[]>([]); const [busy, setBusy] = useState(false);
  const patch = (id: string, change: Partial<Content>) => onChange(contents.map(c => c.id === id ? { ...c, ...change } : c));
  return <><div className="attachment-tools"><button type="button" className="secondary" onClick={() => onChange([...contents, { id: crypto.randomUUID(), kind: 'Markdown', name: '申請内容', markdown: '' }])}><FileText size={16} />Markdown文書</button><label className="button secondary"><FileUp size={16} />{busy ? 'アップロード中…' : 'PDFを追加'}<input type="file" accept="application/pdf,.pdf" disabled={busy} hidden onChange={async e => { const files = Array.from(e.target.files || []); setBusy(true); try { const additions: Content[] = []; for (const f of files) { const stored = await upload(f); additions.push({ id: crypto.randomUUID(), kind: 'Pdf', name: f.name, fileId: stored.id }); } onChange([...contents, ...additions]); } catch (e) { report((e as Error).message); } finally { setBusy(false); e.target.value = ''; } }} multiple /></label></div>
    {contents.length === 0 && <div className="empty-attachments"><FileText size={28} /><strong>伝えたい内容を、自由な組み合わせで。</strong><p>Markdown文書、PDFを追加してください。</p></div>}
    {contents.map((c, i) => <div className="content-card" key={c.id}><div className="content-head"><span className="content-number">{String(i + 1).padStart(2, '0')}</span><input aria-label="添付名" maxLength={200} value={c.name} onChange={e => patch(c.id, { name: e.target.value })} /><span className="pill">{c.kind}</span>{c.kind === 'Markdown' && <button type="button" className="icon-button" aria-label="編集・プレビュー切替" onClick={() => setPreview(p => p.includes(c.id) ? p.filter(id => id !== c.id) : [...p, c.id])}>{preview.includes(c.id) ? <Pencil size={16} /> : <Eye size={16} />}</button>}<button type="button" className="icon-button danger" aria-label="添付を削除" onClick={() => onChange(contents.filter(x => x.id !== c.id))}><Trash2 size={16} /></button></div>{c.kind === 'Markdown' && !preview.includes(c.id) ? <textarea className="markdown-input" aria-label="Markdown本文" value={c.markdown} maxLength={100000} placeholder={'# 概要\n\n申請の背景や確認事項を入力してください。'} onChange={e => patch(c.id, { markdown: e.target.value })} /> : <ContentView item={c} />}</div>)}
    </>;
}
