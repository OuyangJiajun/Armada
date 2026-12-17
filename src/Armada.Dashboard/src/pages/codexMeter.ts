import { listEvents } from '../api/client';

export type Tokens = { input: number; cached: number; output: number };
export const comparison = ({ input, cached, output }: Tokens) => input - cached + output;

const phases = ['setup', 'offline', 'blocked', 'live', 'delivered', 'working', 'unknown'] as const;
export type Meter = {
  measuredUtc: string;
  tokens: Tokens | null;
  requests: number | null;
  attempts: number | null;
  lastInput?: number | null;
  peakInput?: number | null;
  instructionReads?: number | null;
  compactions?: number | null;
  accepted: number | null;
  added: number | null;
  turnsAdded: number | null;
  pending: number | null;
  head: string;
  scope: string;
  lastProgressUtc: string | null;
  lastAcceptedUtc: string | null;
  phase: typeof phases[number];
  blocker: string;
  offlineFiles: number;
  stale: boolean;
  duplicates: number;
  missing: number;
  invalid: number;
};

const count = (value: unknown) =>
  typeof value === 'number' && Number.isSafeInteger(value) && value >= 0 ? value : null;
const timestamp = (value: unknown) =>
  typeof value === 'string' && Number.isFinite(Date.parse(value)) ? value : null;
const text = (value: unknown) => typeof value === 'string' ? value.trim() : '';

// The event envelope is camelized by the API client. The payload is a versioned JSON string.
export async function latestMeter(missionId: string): Promise<Meter | undefined> {
  const type = 'codex.meter';
  const { objects } = await listEvents({ filters: { type, missionId }, pageSize: 1 });
  const event = objects[0];
  if (!event) return;
  if (event.eventType !== type || event.missionId !== missionId || !event.payload)
    throw Error('计量事件与任务不符');

  const data = JSON.parse(event.payload);
  const measuredUtc = timestamp(data?.measuredUtc);
  if (data?.v !== 1 || !measuredUtc) throw Error('计量版本或时间异常');
  const input = count(data.inputTokens);
  const cached = count(data.cachedTokens);
  const output = count(data.outputTokens);
  const tokens = input !== null && cached !== null && output !== null && cached <= input
    ? { input, cached, output } : null;
  return {
    measuredUtc, tokens, requests: count(data.requests), attempts: count(data.attempts),
    lastInput: count(data.lastInput), peakInput: count(data.peakInput),
    instructionReads: count(data.instructionReads), compactions: count(data.compactions),
    accepted: count(data.accepted), added: count(data.added),
    turnsAdded: count(data.turnsAdded), pending: count(data.pending),
    head: text(data.head), scope: text(data.scope),
    lastProgressUtc: timestamp(data.lastProgressUtc), lastAcceptedUtc: timestamp(data.lastAcceptedUtc),
    phase: phases.includes(data.phase) ? data.phase : 'unknown',
    blocker: text(data.blocker), offlineFiles: count(data.offlineFiles) ?? 0, stale: data.stale === true,
    duplicates: count(data.duplicates) ?? 0, missing: count(data.missing) ?? 0, invalid: count(data.invalid) ?? 0,
  };
}

export const defaultBudget = 500_000;
export const budgetKey = (id: string) => 'armada.watch.budget.' + id;
export function loadBudget(id: string) {
  try {
    const stored = localStorage.getItem(budgetKey(id));
    if (stored?.trim()) return count(Number(stored)) ?? defaultBudget;
  } catch { /* Storage may be disabled. Changes still work for this page. */ }
  return defaultBudget;
}

export const budgetReached = (meter: Meter | undefined, budget: number) =>
  budget > 0 && !!meter?.tokens && comparison(meter.tokens) >= budget;
