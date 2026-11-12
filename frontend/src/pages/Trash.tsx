import { useEffect, useState } from 'react';
import { api } from '../api';
import type { Flow } from '../types';
import { date } from '../types';
export function Trash({ restored }: { restored: () => Promise<void> }) {
  const [flows, setFlows] = useState<Flow[]>([]); const [files, setFiles] = useState<{ id: string; name: string; deletedAt: string }[]>([]); const [error, setError] = useState('');
  const [recovered, setRecovered] = useState<{ id: string; name: string }[]>([]);
  const load = async () => { setFlows(await api('/flows?trash=true')); setFiles(await api('/files-trash')); };
  useEffect(() => { void load().catch(e => setError(e.message)); }, []);
  const run = async (action: () => Promise<void>) => { try { await action(); await load(); await restored(); } catch (e) { setError((e as Error).message); } };
  return <><div className="page-heading"><div><div className="eyebrow">RECOVERY</div><h1>ごみ箱</h1><p>削除から30日以内は復元できます。</p></div></div>{error && <p className="error">{error}</p>}<section className="panel"><h2>削除した申請</h2>{!flows.length && <p className="muted">削除した申請はありません。</p>}{flows.map(f => <div className="run-row" key={f.id}><div><strong>{f.data.title || '無題の申請'}</strong><p>{date(f.data.deletedAt!)} に削除</p></div><button className="secondary" onClick={() => void run(async () => { await api(`/flows/${f.id}/restore`, 'POST', { version: f.version }); })}>復元</button></div>)}</section><section className="panel"><h2>未使用の添付ファイル</h2>{recovered.length > 0 && <div className="recovery-links">{recovered.map(f => <a key={f.id} href={`/api/files/${f.id}`} target="_blank" rel="noreferrer">復元した {f.name} を開く・保存</a>)}</div>}{!files.length && <p className="muted">復元対象のファイルはありません。</p>}{files.map(f => <div className="run-row" key={f.id}><div><strong>{f.name}</strong><p>{date(f.deletedAt)} に削除</p></div><button className="secondary" onClick={() => void run(async () => { await api(`/files/${f.id}/restore`, 'POST'); setRecovered(old => [...old, { id: f.id, name: f.name }]); })}>復元</button></div>)}</section></>;
}
