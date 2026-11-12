import { useEffect, useRef, useState } from 'react';
import { Globe, ArrowRight, X } from 'lucide-react';
import type { Content } from '../types';
import { api, upload } from '../api';
type Lease = { id: string; origin: string; viewerUrl: string; sourceUrl: string };
export function WebCapture({ onAdd, onClose }: { onAdd: (c: Content) => void; onClose: () => void }) {
  const frame = useRef<HTMLIFrameElement>(null);
  const current = useRef<Lease | null>(null);
  const pending = useRef(false);
  const mounted = useRef(true);
  const [url, setUrl] = useState('https://example.com');
  const [lease, setLease] = useState<Lease | null>(null);
  const [error, setError] = useState('');
  const [busy, setBusy] = useState(false);
  const supported = 'content' in HTMLCanvasElement.prototype && 'drawElementImage' in CanvasRenderingContext2D.prototype;
  const release = async (l: Lease | null) => { if (l) await api(`/captures/${l.id}`, 'DELETE').catch(() => {}); };
  const navigate = async (target = url) => {
    if (pending.current) return;
    pending.current = true; setBusy(true); setError('');
    try {
      const u = new URL(target);
      if (!['http:', 'https:'].includes(u.protocol) || u.username || u.password) throw Error('認証情報を含まないHTTP(S) URLを指定してください。');
      const next = await api<Lease>('/captures', 'POST', { url: u.href });
      if (!mounted.current) { await release(next); return; }
      const old = current.current; current.current = next; setLease(next); setUrl(u.href);
      await release(old);
    } catch (e) { if (mounted.current) setError((e as Error).message); }
    finally { pending.current = false; if (mounted.current) setBusy(false); }
  };
  useEffect(() => {
    mounted.current = true;
    return () => { mounted.current = false; void release(current.current); current.current = null; };
  }, []);
  useEffect(() => {
    const receive = async (event: MessageEvent) => {
      const l = current.current;
      if (!l || event.origin !== l.origin || event.source !== frame.current?.contentWindow || event.data?.id !== l.id) return;
      if (event.data.type === 'orbit:navigate' && typeof event.data.url === 'string') { await navigate(event.data.url); return; }
      if (event.data.type === 'orbit:error') { setError(String(event.data.message)); return; }
      if (event.data.type !== 'orbit:captured' || pending.current) return;
      pending.current = true; setBusy(true); setError('');
      try {
        const { blob, sourceUrl, name, capturedAt } = event.data;
        if (!(blob instanceof Blob) || blob.type !== 'image/png' || blob.size > 10 * 1024 * 1024) throw Error('撮影画像が不正です。');
        const source = new URL(sourceUrl);
        if (!['http:', 'https:'].includes(source.protocol) || !Number.isFinite(Date.parse(capturedAt))) throw Error('撮影情報が不正です。');
        const file = await upload(new File([blob], 'web-snapshot.png', { type: 'image/png' }));
        if (!mounted.current) return;
        onAdd({ id: crypto.randomUUID(), kind: 'Web', name: String(name).slice(0, 200), fileId: file.id, sourceUrl: source.href, capturedAt }); onClose();
      } catch (e) { if (mounted.current) setError((e as Error).message); }
      finally { pending.current = false; if (mounted.current) setBusy(false); }
    };
    window.addEventListener('message', receive);
    return () => window.removeEventListener('message', receive);
  });
  return <div className="modal-backdrop"><section className="modal capture-modal" role="dialog" aria-modal="true" aria-label="Webスナップショット"><div className="section-head"><div><div className="eyebrow">WEB SNAPSHOT</div><h2>ページを開いて、そのまま添付。</h2></div><button className="icon-button" aria-label="閉じる" onClick={onClose}><X /></button></div><p className="muted">サイトごとに、このログインセッション専用の撮影ポートを準備します。目的のページまで移動し、表示内の「決定」を押してください。</p><div className="row"><Globe size={18} /><input aria-label="参照URL" value={url} onChange={e => setUrl(e.target.value)} /><button className="secondary" disabled={busy || !supported} onClick={() => void navigate()}>{busy ? '処理中…' : '表示'}<ArrowRight size={15} /></button></div>
    {!supported && <p className="notice">このブラウザーはHTML-in-Canvasに未対応です。Chrome 157以降で開いてください。</p>}{error && <p role="alert" className="error">{error}</p>}
    {lease && <iframe className="proxy-capture-frame" ref={frame} title="専用ポートのWeb撮影画面" src={lease.viewerUrl} referrerPolicy="no-referrer" />}
    <div className="modal-footer"><small>閲覧用にスクリプト・フォーム送信・入れ子iframeを無効化します。閉じると専用ポートを解放します。保存後に添付プレビューを確認してください。</small>{lease && <span className="pill">PORT {new URL(lease.origin).port}</span>}</div></section></div>;
}
