import { useCallback, useEffect, useRef, useState } from 'react';
import { bindVesselCheckout, inspectVesselCheckouts } from '../../api/client';
import { useLocale } from '../../context/LocaleContext';
import type { VesselCheckoutHost, VesselCheckoutReport } from '../../types/models';

const sources = {
  Mapped: ['Bound', '已绑定'],
  Discovered: ['Auto-detected', '自动发现'],
  Clone: ['Managed clone', '托管克隆'],
  Unbound: ['Unbound', '未绑定'],
  Offline: ['Offline', '离线'],
  Error: ['Error', '异常'],
};

function Commit({ value }: { value?: string | null }) {
  return <code className="mono" title={value ?? undefined}>{value?.slice(0, 10) || '—'}</code>;
}

function HostDetails({ host, defaultBranch }: { host: VesselCheckoutHost; defaultBranch: string }) {
  const { locale } = useLocale();
  const zh = locale?.startsWith('zh');
  const offline = !host.connected || host.source === 'Offline';
  const ready = !offline && host.ready;
  const differentBase = ready && host.remoteChecked && host.remoteHead && host.head && host.remoteHead !== host.head;
  const message = zh && differentBase
    ? '主目录与远端版本不同。新任务从远端基线开始，保留主目录当前版本。'
    : host.message;
  const status = offline ? (zh ? '离线' : 'Offline')
    : !ready ? (zh ? '需处理' : 'Needs attention')
    : host.remoteChecked ? (zh ? '已就绪' : 'Ready') : (zh ? '本地就绪' : 'Local ready');
  return <>
    <div className="checkout-heading">
      <strong data-i18n-skip="true">{host.hostName}</strong>
      <span className={'readiness-pill ' + (ready ? 'ready' : 'error')}>{status}</span>
    </div>
    <div className="text-dim">{host.harborId ? <>Harbor · <code>{host.harborId}</code></> : 'Admiral'}</div>
    <div data-i18n-skip="true">{host.captainNames?.join(' · ') || (zh ? '未分配 Captain' : 'No captains assigned')}</div>
    <dl>
      <dt>{zh ? '目录' : 'Directory'}</dt>
      <dd>{sources[host.source]?.[zh ? 1 : 0] ?? host.source}</dd>
      {host.path && <dd className="checkout-path mono">{host.path}</dd>}
      <dt>{zh ? '当前分支' : 'Branch'}</dt>
      <dd className="mono">{host.branch || '—'}</dd>
      <dt>HEAD</dt>
      <dd><Commit value={host.head} /></dd>
      <dt data-i18n-skip="true">{zh ? '远端' : 'Remote'} {defaultBranch}</dt>
      <dd>{host.remoteChecked ? <Commit value={host.remoteHead} /> : (zh ? '未检查' : 'Not checked')}</dd>
    </dl>
    {message && <div className={ready ? 'text-dim' : 'field-error'}>{message}</div>}
  </>;
}

interface Editor {
  harborId: string | null;
  path: string;
}

function failure(summary: string, err: unknown) {
  return err instanceof Error && err.message ? summary + ' · ' + err.message : summary;
}

export default function VesselCheckoutsCard({ vesselId, onBound }: { vesselId: string; onBound?: () => void }) {
  const { locale } = useLocale();
  const zh = locale?.startsWith('zh');
  const [report, setReport] = useState<VesselCheckoutReport | null>(null);
  const inspection = useRef<AbortController | null>(null);
  const [busy, setBusy] = useState<'local' | 'remote' | 'bind' | null>('local');
  const [editor, setEditor] = useState<Editor | null>(null);
  const [error, setError] = useState('');
  const [saved, setSaved] = useState(false);

  const inspect = useCallback(async (checkRemote: boolean) => {
    const controller = new AbortController();
    inspection.current = controller;
    const { signal } = controller;
    setBusy(checkRemote ? 'remote' : 'local');
    setError('');
    try {
      const result = await inspectVesselCheckouts(vesselId, checkRemote, signal);
      if (!signal.aborted) setReport(result);
    } catch (err) {
      if (signal.aborted) return;
      setReport(null);
      const summary = checkRemote ? (zh ? 'Git 远端检查失败' : 'Git remote check failed')
        : (zh ? '目录检查失败' : 'Could not inspect directories');
      setError(failure(summary, err));
    } finally {
      if (!signal.aborted) setBusy(null);
    }
  }, [vesselId, zh]);

  useEffect(() => {
    void inspect(false);
    return () => inspection.current?.abort();
  }, [inspect]);

  async function bind() {
    if (!editor || busy) return;
    const path = editor.path.trim();
    // The target machine, not the browser, verifies the repository and its remote.
    if (!/^(?:[a-z]:[\\/]|\\\\[^\\]+\\[^\\]+|\/)/i.test(path)) {
      setError(zh ? '请输入这台机器上的项目绝对路径。' : 'Enter an absolute project path on this host.');
      return;
    }
    setError('');
    setBusy('bind');
    const signal = inspection.current?.signal;
    try {
      await bindVesselCheckout(vesselId, editor.harborId, path);
    } catch (err) {
      setError(failure(zh ? '绑定目录失败' : 'Could not bind directory', err));
      setBusy(null);
      return;
    }
    // Never reload the previous vessel if the user navigated away during the PUT.
    if (signal?.aborted) return;
    setEditor(null);
    setSaved(true);
    setReport(null);
    void inspect(false);
    onBound?.();
  }

  const disabled = busy !== null || editor !== null;
  const checked = report?.hosts.filter(host => host.remoteChecked && host.remoteHead) ?? [];
  const divergent = new Set(checked.map(host => host.remoteHead)).size > 1;
  const alert = error && <div className="alert alert-error" role="alert">{error}</div>;
  return (
    <section className="card readiness-panel vessel-checkouts" aria-busy={busy !== null}>
      <div className="readiness-panel-header">
        <div>
          <h3>{zh ? '项目目录与派发前检查' : 'Project directories and pre-dispatch checks'}</h3>
          <div className="readiness-panel-meta">{zh
            ? '绑定已有仓库后，新任务会从远端基线创建独立工作树，保留原目录中的改动。'
            : 'New missions on bound checkouts start in separate worktrees from the remote base. Local edits stay in place.'}</div>
        </div>
        <div className="checkout-actions">
          <button type="button" className="btn btn-sm" disabled={disabled} onClick={() => { setSaved(false); void inspect(false); }}>
            {zh ? '刷新目录' : 'Refresh directories'}
          </button>
          <button type="button" className="btn btn-sm btn-primary" disabled={disabled} onClick={() => { setSaved(false); void inspect(true); }}>
            {zh ? '检查 Git 远端' : 'Check Git remotes'}
          </button>
        </div>
      </div>
      {busy && !editor && <div role="status" className="text-dim">{busy === 'remote'
        ? (zh ? '正在从各机器检查 Git 远端…' : 'Checking Git remotes from each host…')
        : (zh ? '正在检查项目目录…' : 'Checking project directories…')}</div>}
      {saved && !busy && <div role="status" className="text-dim">{zh ? '目录绑定已保存。' : 'Directory binding saved.'}</div>}
      {!editor && alert}
      {!busy && !error && report && checked.length > 0 && (
        <div role="status" className={divergent ? 'field-error' : 'text-dim'}>
          {zh ? '远端检查通过' : 'Remote checks passed'} {checked.length}/{report.hosts.length}
          {divergent && (zh ? ' · 各机读到的远端提交不同，请重新检查后再并行派发。' : ' · Remote commits differ. Recheck before parallel dispatch.')}
        </div>
      )}
      {report?.hosts.length === 0 && <div className="text-dim">{zh ? '暂无执行机器。' : 'No execution hosts.'}</div>}
      <div className="readiness-info-grid">
        {report?.hosts.map(host => {
          const harborId = host.harborId ?? null;
          const canBind = report.canBind && host.canBind && host.connected && host.source !== 'Offline';
          return (
            <article key={harborId ?? 'admiral'} className="readiness-info-card" aria-label={host.hostName + ' · ' + (harborId ?? 'Admiral')}>
              <HostDetails host={host} defaultBranch={report.defaultBranch} />
              {canBind && (editor && editor.harborId === harborId ? (
                <form className="form-group" onSubmit={event => { event.preventDefault(); void bind(); }}>
                  <label>
                    {zh ? '该机器上已有项目的绝对路径' : 'Absolute path to an existing project on this host'}
                    <input type="text" value={editor.path} disabled={busy !== null} autoFocus spellCheck={false}
                      placeholder="D:\Projects\repo"
                      onChange={event => { setEditor({ harborId, path: event.target.value }); setError(''); }} />
                  </label>
                  {alert}
                  <div className="checkout-actions">
                    <button type="submit" className="btn btn-primary btn-sm" disabled={!editor.path.trim() || busy !== null}>
                      {busy ? (zh ? '正在绑定…' : 'Binding…') : (zh ? '保存绑定' : 'Save binding')}
                    </button>
                    <button type="button" className="btn btn-sm" disabled={busy !== null} onClick={() => { setEditor(null); setError(''); }}>
                      {zh ? '取消' : 'Cancel'}
                    </button>
                  </div>
                </form>
              ) : (
                <button type="button" className="btn btn-sm" disabled={disabled} onClick={() => { setSaved(false); setEditor({ harborId, path: host.path ?? '' }); }}>
                  {host.source === 'Mapped' ? (zh ? '更改目录' : 'Change directory') : (zh ? '绑定目录' : 'Bind directory')}
                </button>
              ))}
            </article>
          );
        })}
      </div>
    </section>
  );
}
