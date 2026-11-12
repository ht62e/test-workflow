import { useEffect, useRef, useState, useSyncExternalStore } from 'react';
import { Download, RefreshCw, WifiOff, X } from 'lucide-react';
import { applyPwaUpdate, getPwaState, installPwa, subscribePwa } from '../pwa';

export function PwaControls() {
  const state = useSyncExternalStore(subscribePwa, getPwaState);
  const [help, setHelp] = useState(false); const [updating, setUpdating] = useState(false); const [error, setError] = useState('');
  const dialog = useRef<HTMLDialogElement>(null); const updateDialog = useRef<HTMLDivElement>(null); const helpButton = useRef<HTMLButtonElement>(null);
  useEffect(() => {
    if (help && !dialog.current?.open) dialog.current?.showModal();
    else if (!help && dialog.current?.open) dialog.current.close();
  }, [help]);
  useEffect(() => {
    const root = document.getElementById('application-root'); if (root) root.inert = updating;
    if (updating) updateDialog.current?.focus();
    return () => { if (root) root.inert = false; };
  }, [updating]);
  const install = async () => {
    setError('');
    if (!state.installReady) { setHelp(true); return; }
    try { await installPwa(); } catch { setError('インストール画面を開けませんでした。ブラウザーのメニューからお試しください。'); setHelp(true); }
  };
  const update = async () => {
    if (updating) return;
    setUpdating(true); setError('');
    try { await applyPwaUpdate(); }
    catch (e) { setError((e as Error).message); setUpdating(false); }
  };
  return <>
    <div className="pwa-controls" aria-label="アプリの状態">
      {!state.online && <div className="pwa-notice" role="status"><WifiOff size={17} /><span>ネットワーク未接続です。申請・承認は接続後に操作してください。</span></div>}
      {state.updateReady && <div className="pwa-notice pwa-update" role="status"><RefreshCw size={17} /><span>新しいバージョンを利用できます。</span><button className="secondary" disabled={updating || !state.online} onClick={() => void update()}>保存して更新</button></div>}
      {(error || state.error) && <div className="pwa-notice pwa-error" role="alert">{error || state.error}</div>}
      {!state.installed && <button ref={helpButton} className="pwa-install-button" onClick={() => void install()}><Download size={15} />{state.installReady ? 'アプリをインストール' : 'アプリとして使う'}</button>}
    </div>
    <dialog ref={dialog} className="pwa-help-dialog" onCancel={() => setHelp(false)} onClose={() => { setHelp(false); helpButton.current?.focus(); }} aria-labelledby="pwa-help-title">
      <div className="section-head"><h2 id="pwa-help-title">ORBITをアプリとして使う</h2><button className="icon-button" aria-label="インストール案内を閉じる" onClick={() => setHelp(false)}><X size={18} /></button></div>
      <p>インストールすると、専用ウィンドウやホーム画面からワークスペースを開けます。</p>
      <ul><li>Chrome・Edge：ブラウザーのアドレスバーのインストールアイコン、またはメニューの「インストール」を選びます。</li><li>iPhone・iPad：Safariの共有メニューから「ホーム画面に追加」を選びます。</li></ul>
      {!window.isSecureContext && <p className="error">インストールするには、HTTPSで公開されたワークスペースへアクセスしてください。</p>}
      <p className="muted small">申請・承認・添付の閲覧にはネットワーク接続が必要です。Webページの撮影は、HTML-in-Canvasに対応したChrome 157以降を使用してください。</p>
      <button className="primary" onClick={() => setHelp(false)}>閉じる</button>
    </dialog>
    {updating && <div className="pwa-update-blocker" role="dialog" aria-modal="true" aria-label="アプリを更新しています" tabIndex={-1} ref={updateDialog}><RefreshCw className="spin" /><strong>入力と処理の保存を確認して更新しています…</strong></div>}
  </>;
}
