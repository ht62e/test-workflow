import { useRef, useState } from 'react';
import { Pencil, Trash2, Users } from 'lucide-react';
import { api } from '../api';
import type { Person } from '../types';

const sourceLabels = { BuiltIn: 'ビルトイン管理者', Local: 'ローカル', Ldap: 'LDAP' };
const emptyLocalUser = { login: '', name: '', password: '' };
type Run = (work: () => Promise<void>, success: string) => Promise<void>;

export function UserAdministration({ people, reload, busy, run }: {
  people: Person[];
  reload: () => Promise<void>;
  busy: boolean;
  run: Run;
}) {
  const [ldapUser, setLdapUser] = useState({ login: '', name: '' });
  const [localUser, setLocalUser] = useState(emptyLocalUser);
  const [editing, setEditing] = useState<Person>();
  const [deleting, setDeleting] = useState<Person>();
  const loginField = useRef<HTMLInputElement>(null);

  function resetLocalForm() {
    setEditing(undefined);
    setLocalUser(emptyLocalUser);
  }

  return <section className="panel user-administration" aria-labelledby="user-admin-title">
    <h2 id="user-admin-title"><Users size={18} />ユーザー管理</h2>
    <form onSubmit={event => {
      event.preventDefault();
      void run(async () => {
        await api(editing ? `/admin/local-users/${editing.id}` : '/admin/local-users', editing ? 'PUT' : 'POST', localUser);
        resetLocalForm();
        await reload();
      }, editing ? 'ローカルユーザーを更新しました。' : 'ローカルユーザーを作成しました。');
    }}>
      <fieldset className="composer-fields" disabled={busy || !!deleting}>
        <h3>{editing ? `${editing.name} のローカルユーザー設定` : 'ローカルユーザーを作成'}</h3>
        <div className="form-grid">
          <label>ログインID<input ref={loginField} required maxLength={100} value={localUser.login} onChange={e => setLocalUser({ ...localUser, login: e.target.value })} /></label>
          <label>表示名<input required maxLength={100} value={localUser.name} onChange={e => setLocalUser({ ...localUser, name: e.target.value })} /></label>
          <label>{editing ? '新しいパスワード（変更する場合のみ）' : '初期パスワード（12文字以上）'}<input type="password" autoComplete="new-password" required={!editing} minLength={12} maxLength={200} value={localUser.password} onChange={e => setLocalUser({ ...localUser, password: e.target.value })} /></label>
        </div>
        {editing && <p className="muted small">ログインIDまたはパスワードを変更すると、既存のログインセッションが失効します。</p>}
        <div className="row wrap">
          <button className="primary">{editing ? '変更を保存' : 'ローカルユーザーを作成'}</button>
          {editing && <button type="button" className="secondary" onClick={resetLocalForm}>キャンセル</button>}
        </div>
      </fieldset>
    </form>

    <form onSubmit={event => {
      event.preventDefault();
      void run(async () => {
        await api('/admin/people', 'POST', ldapUser);
        setLdapUser({ login: '', name: '' });
        await reload();
      }, 'LDAPユーザーを事前登録しました。');
    }}>
      <fieldset className="composer-fields" disabled={busy || !!deleting}>
        <h3>LDAPユーザーを事前登録</h3>
        <p className="muted small">LDAPユーザーは初回ログイン時にも自動登録されます。</p>
        <div className="form-grid">
          <label>LDAPログインID<input required maxLength={100} value={ldapUser.login} onChange={e => setLdapUser({ ...ldapUser, login: e.target.value })} /></label>
          <label>表示名<input required maxLength={100} value={ldapUser.name} onChange={e => setLdapUser({ ...ldapUser, name: e.target.value })} /></label>
        </div>
        <button className="secondary">LDAPユーザーを登録</button>
      </fieldset>
    </form>

    <h3>登録ユーザー</h3>
    <div className="table-scroll">
      <table>
        <thead><tr><th scope="col">表示名</th><th scope="col">ログインID</th><th scope="col">認証方式</th><th scope="col">状態</th><th scope="col">操作</th></tr></thead>
        <tbody>{people.map(person => <tr key={person.id}>
          <td>{person.name}</td>
          <td>{person.login}</td>
          <td><span className="pill">{sourceLabels[person.authenticationSource]}</span></td>
          <td>{person.deleted ? '削除済み' : person.disabled ? '利用停止' : '有効'}</td>
          <td>{person.authenticationSource === 'Local' && !person.deleted && (deleting?.id === person.id ? <>
            <p className="user-delete-note" role="alert">{person.name}を削除しますか？ログインと既存のセッションを無効にし、グループの所属を解除します。申請と操作履歴は残ります。</p>
            <div className="row wrap">
              <button type="button" className="secondary danger" disabled={busy} onClick={() => {
                void run(async () => {
                  await api(`/admin/local-users/${person.id}`, 'DELETE');
                  if (editing?.id === person.id) resetLocalForm();
                  setDeleting(undefined);
                  await reload();
                }, 'ローカルユーザーを削除しました。');
              }}>削除を確定</button>
              <button type="button" className="secondary" disabled={busy} onClick={() => setDeleting(undefined)}>キャンセル</button>
            </div>
          </> : <div className="row">
            <button type="button" className="quiet" disabled={busy || !!deleting} aria-label={`${person.name}を編集`} onClick={() => {
              setEditing(person);
              setLocalUser({ login: person.login, name: person.name, password: '' });
              loginField.current?.focus();
            }}><Pencil size={14} />編集</button>
            <button type="button" className="quiet danger" disabled={busy || !!deleting} aria-label={`${person.name}を削除`} onClick={() => setDeleting(person)}><Trash2 size={14} />削除</button>
          </div>)}</td>
        </tr>)}</tbody>
      </table>
    </div>
  </section>;
}
