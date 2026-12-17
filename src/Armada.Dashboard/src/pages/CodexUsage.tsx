import { useState } from 'react';
import { clean, meterDelayed, totals, type Station } from './codexFeed';
import { budgetReached, comparison, type Meter, type Tokens } from './codexMeter';

const phaseNames: Record<Meter['phase'], string> = {
  setup: '准备中', offline: '离线工作', blocked: '受阻', live: '实机采集',
  delivered: '已交付', working: '处理中', unknown: '阶段未知',
};
const number = (value: number | null) => value === null ? '未知' : value.toLocaleString('zh-CN');
const date = (utc: string) => new Date(utc).toLocaleString('zh-CN', {
  month: '2-digit', day: '2-digit', hour: '2-digit', minute: '2-digit', second: '2-digit', hour12: false,
});

function TokenCounts({ tokens }: { tokens: Tokens | null }) {
  if (!tokens) return <span className="cw-meta">暂无 Token 计量</span>;
  return <div className="cw-counts">
    <strong>比较量 {number(comparison(tokens))}</strong>
    <span>累计 Token {number(tokens.input + tokens.output)}</span>
    <span>输入（含缓存）{number(tokens.input)}</span>
    <span>缓存 {number(tokens.cached)}</span>
    <span>未缓存输入 {number(tokens.input - tokens.cached)}</span>
    <span>输出 {number(tokens.output)}</span>
  </div>;
}

export function PageUsage({ rows, now }: { rows: Station[]; now: number }) {
  const { missions, measured, incomplete, tokens } = totals(rows, now);
  if (!missions) return null;
  return <div className="cw-summary">
    <div className="cw-line">
      <strong>全页合计</strong>
      <span className="cw-meta">已计量 {measured} / {missions} 个任务</span>
      {incomplete > 0 && <span className="cw-caution">其中 {incomplete} 项延迟或不完整</span>}
    </div>
    <TokenCounts tokens={tokens} />
    <div className="cw-meta">比较量 = 未缓存输入 + 输出，供任务间比较，不代表订阅额度。预算按比较量提醒，填 0 关闭。</div>
  </div>;
}

function Budget({ meter, budget, onSave }: {
  meter?: Meter; budget: number; onSave: (value: number) => void;
}) {
  const [draft, setDraft] = useState(String(budget));
  const used = meter?.tokens && comparison(meter.tokens);
  return <form className="cw-budget cw-line" onSubmit={event => {
    event.preventDefault();
    const value = Number(draft);
    if (!draft || value < 0 || !Number.isSafeInteger(value)) return;
    setDraft(String(value));
    onSave(value);
  }}>
    <label>提醒预算 <input type="number" required min="0" max={Number.MAX_SAFE_INTEGER} step="1"
      value={draft} onChange={event => setDraft(event.target.value)} /></label>
    {draft !== String(budget) && <button type="submit">保存</button>}
    {!budget ? <span className="cw-meta">已关闭</span> : used != null &&
      <span className={budgetReached(meter, budget) ? 'cw-danger' : 'cw-meta'}>
        已用 {number(Math.floor(used / budget * 100))}%
      </span>}
  </form>;
}

function Progress({ meter }: { meter: Meter }) {
  const { added, accepted, turnsAdded, pending, tokens, duplicates, missing, invalid } = meter;
  const hasReport = !!meter.scope || [added, accepted, turnsAdded, pending].some(n => n !== null);
  return <>
    <div className="cw-line">
      <strong>{phaseNames[meter.phase]}</strong>
      {meter.offlineFiles > 0 && <span>教师或报告改动 {number(meter.offlineFiles)} 个文件</span>}
      <span>最近进展 {meter.lastProgressUtc ? date(meter.lastProgressUtc) : '暂无记录'}</span>
    </div>
    {meter.blocker && <div className="cw-danger">{clean(meter.blocker)}</div>}
    {hasReport && <>
      <div className="cw-line">
        {added !== null && <strong className={added > 0 ? 'cw-live' : ''}>{added > 0 ? '首件已验收' : '首件未验收'}</strong>}
        <span>本任务新增 {number(added)} 张 · {number(turnsAdded)} 轮</span>
        {added !== null && added > 0 && tokens &&
          <span>单张比较量 {number(Math.round(comparison(tokens) / added))}</span>}
      </div>
      <div className="cw-line">
        <span>总通过 {number(accepted)} 张 · 待处理 {number(pending)} 张</span>
        {meter.lastAcceptedUtc && <span>最近验收 {date(meter.lastAcceptedUtc)}</span>}
      </div>
      <div className="cw-line cw-meta">
        <span>按已提交清单和训练文件变更统计</span>
        <span>最新提交 {clean(meter.head) || '未知'}</span>
        {meter.scope && <span>{clean(meter.scope)}</span>}
      </div>
    </>}
    {duplicates + missing + invalid > 0 && <div className="cw-caution">
      清单异常 · 重复 {duplicates} · 缺失 {missing} · 无效 {invalid}
    </div>}
  </>;
}

export function TaskUsage({ row, now, budget, onSave }: {
  row: Station; now: number; budget: number; onSave: (value: number) => void;
}) {
  const { meter, meterError } = row;
  return <div className="cw-meter">
    <TokenCounts tokens={meter?.tokens ?? null} />
    <Budget meter={meter} budget={budget} onSave={onSave} />
    <div className="cw-line cw-meta">
      {meterError && <span className="cw-caution">计量读取失败{meter && '，保留上次结果'}</span>}
      {meterDelayed(row, now) && <span className="cw-caution">计量延迟</span>}
      {meter?.stale && <span className="cw-caution">采集不完整</span>}
      {meter && <span>计量于 {date(meter.measuredUtc)} · {number(meter.requests)} 次请求 · {number(meter.attempts)} 次尝试</span>}
    </div>
    {meter?.lastInput != null && <div className="cw-line cw-meta">
      <span>最近一次输入 {number(meter.lastInput)} · 峰值 {number(meter.peakInput ?? null)}</span>
      <span>上下文压缩 {number(meter.compactions ?? null)} 次</span>
      <span title="按含有 AGENTS.override.md 的读取命令估算，包括必要补读">指令文件读取约 {number(meter.instructionReads ?? null)} 次</span>
    </div>}
    {meter && <Progress meter={meter} />}
  </div>;
}
