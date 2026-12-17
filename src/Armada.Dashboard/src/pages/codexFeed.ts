import { getMissionLogSlice } from '../api/client';
import type { Captain, MissionSummary } from '../types/models';
import type { Meter } from './codexMeter';

export const live = (s: string) => ['InProgress','Testing','Verifying','Assigned'].includes(s);
export const attention: Record<string,string> = {
  Failed:'任务失败', LandingFailed:'合并失败', Blocked:'任务受阻', Review:'等待审核',
};
export type Feed = { lines: string[]; total: number; changed: number; unavailable?: boolean };
export type Station = {
  captain?: Captain; mission?: MissionSummary; host?: string; offline?: boolean;
  feed?: Feed; reason?: string; trigger?: string;
  meter?: Meter; meterError?: boolean;
};

export function meterDelayed({ mission, meter }: Station, now: number) {
  if (!mission || !live(mission.status)) return false;
  const since = meter?.measuredUtc ?? mission.startedUtc;
  return !!since && now - Date.parse(since) > 180_000;
}

export function totals(rows: Station[], now: number) {
  const seen = new Set<string>();
  const tokens = { input: 0, cached: 0, output: 0 };
  let measured = 0, incomplete = 0;
  for (const row of rows) {
    const { mission, meter } = row;
    if (!mission || seen.has(mission.id)) continue;
    seen.add(mission.id);
    if (!meter?.tokens) continue;
    measured++;
    if (row.meterError || meter.stale || meterDelayed(row, now)) incomplete++;
    tokens.input += meter.tokens.input;
    tokens.cached += meter.tokens.cached;
    tokens.output += meter.tokens.output;
  }
  return { missions: seen.size, measured, incomplete, tokens: measured ? tokens : null };
}

export function selectMissions(c: Captain, missions: MissionSummary[]) {
  const own = missions.filter(m => m.captainId === c.id || c.activeMissionIds?.includes(m.id))
    .sort((a,b) => b.createdUtc.localeCompare(a.createdUtc));
  const current = own.filter(m => live(m.status) || m.status === 'Blocked' || m.status === 'Review');
  return current.length ? current : own.slice(0,1);
}

export function clean(line: string) {
  return line.replace(/(https?:\/\/)[^/\s@]+@/gi, '$1***@')
    .replace(/((?:authorization|x-token|api[_-]?key|password|access_token|refresh_token|secret)["']?\s*[:=]\s*["']?)(?:Bearer\s+)?[^"'\s,;]+/gi, '$1***')
    .replace(/\b(?:sk-|glpat-|ghp_)[\w-]{12,}/g, '***');
}

const size = 100;
export async function tail(id: string, previous?: Feed): Promise<Feed> {
  // The API counts from the beginning, even when requesting only one line.
  let offset = Math.max(0,(previous?.total ?? 0)-size);
  let part = await getMissionLogSlice(id,offset,previous ? size+50 : 1);
  if (part.totalLines < offset || offset+part.lines < part.totalLines) {
    offset = Math.max(0,part.totalLines-size);
    part = await getMissionLogSlice(id,offset,size+10);
  }
  if (!part.lines && previous?.lines.length) return {...previous, unavailable:true};
  const lines = part.log ? part.log.split(/\r?\n/).slice(-size).map(clean) : [];
  const activity = (rows: string[]) => rows.filter(s => s.trim() && !s.startsWith('[stderr]')).slice(-1)[0];
  const changed = !previous || activity(lines) !== activity(previous.lines)
    || (part.totalLines > previous.total && lines.slice(previous.total-part.totalLines).some(s => s.startsWith('> ')));
  return { lines, total:part.totalLines, changed:changed ? Date.now() : previous.changed };
}

export function warning(row: Station, now: number, minutes: number) {
  const {mission:m,captain:c,feed,meter} = row;
  if (m && attention[m.status]) return attention[m.status];
  if (row.offline) return '执行机离线';
  if (row.trigger) return row.trigger;
  if (!m || !live(m.status)) return '';
  if (meter?.phase === 'blocked' || meter?.blocker)
    return meter.phase === 'offline' ? '受阻，仍在做离线工作' : '任务受阻';
  if (feed?.unavailable) return '日志读取失败';
  if (m.status === 'Assigned') return '';
  const last = feed?.lines.filter(line=>line.startsWith('> ') || line.startsWith('Reconnecting')).slice(-1)[0] || '';
  if (/^Reconnecting.*[3-9]\//.test(last)) return '正在反复重连';
  if (/^> (?:\[ARMADA:RESULT\] BLOCKED|blocked\b|I(?: am|'m) blocked|需要(?:你|用户|人工)|请手动|任务受阻|当前阻塞)/i.test(last))
    return '请查看最新输出';
  const heartbeat = Date.parse(c?.lastHeartbeatUtc || m.startedUtc || '');
  if (now - heartbeat >= minutes*60000) return '心跳中断';
  const progress = meter?.lastProgressUtc ? Date.parse(meter.lastProgressUtc) : 0;
  if (feed && now - Math.max(feed.changed, progress) >= minutes*60000) return '日志和进展静默';
  // A noisy log is not a checkpoint. Never let this browser-only warning stop offline or live work.
  if (meter?.scope && !meter.stale && !row.meterError && !meterDelayed(row, now)
    && meter.phase !== 'setup' && progress > 0 && now - progress >= 15*60000)
    return '15 分钟未见编辑或新提交，请核对进展';
  return '';
}
