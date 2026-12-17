import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { act, cleanup, fireEvent, render, screen, waitFor, within } from '@testing-library/react';
import { MemoryRouter } from 'react-router-dom';
import { getMissionLogSlice, listCaptains, listEvents, listMissionSummaries } from '../api/client';
import type { ArmadaEvent, Captain, EnumerationResult, MissionSummary } from '../types/models';
import { budgetKey, latestMeter, loadBudget } from './codexMeter';
import CodexWatch from './CodexWatch';

vi.mock('../api/client', () => ({
  getMissionLogSlice: vi.fn(), listCaptains: vi.fn(), listMissionSummaries: vi.fn(), listEvents: vi.fn(),
  listCliPermissionRequests: async () => [], listHarbors: async () => [],
}));
vi.mock('../context/WebSocketContext', () => {
  const subscribe = () => () => {};
  return { useWebSocket: () => ({ subscribe }) };
});

function page<T>(...objects: T[]): EnumerationResult<T> {
  return { success:true, pageNumber:1, pageSize:100, totalPages:1, totalRecords:objects.length, totalMs:1, objects };
}
const mission = { id:'m', title:'采集一', status:'InProgress', captainId:'c', createdUtc:'2026-12-17' } as MissionSummary;
function event(values: Record<string, unknown> = {}): ArmadaEvent {
  return {
    missionId:mission.id, eventType:'codex.meter',
    payload:JSON.stringify({
      v:1, measuredUtc:new Date().toISOString(), inputTokens:700000, cachedTokens:220000, outputTokens:20000,
      requests:20, attempts:2, phase:'live', added:2, turnsAdded:3, accepted:8, pending:4, head:'123abcd',
      ...values,
    }),
  } as ArmadaEvent;
}
const mount = () => render(<MemoryRouter><CodexWatch /></MemoryRouter>);
const refresh = () => fireEvent.click(screen.getByRole('button', { name:'刷新' }));

beforeEach(() => {
  localStorage.clear();
  const captain = { id:'c', name:'工位一', runtime:'Codex', lastHeartbeatUtc:new Date().toISOString() } as Captain;
  vi.mocked(listCaptains).mockResolvedValue(page(captain));
  vi.mocked(listMissionSummaries).mockResolvedValue(page(mission));
  vi.mocked(listEvents).mockResolvedValue(page(event()));
  vi.mocked(getMissionLogSlice).mockResolvedValue({totalLines:1,lines:1,log:'> Running git'});
});
afterEach(() => {
  cleanup();
  vi.unstubAllGlobals();
  vi.resetAllMocks();
  localStorage.clear();
});

describe('Codex meter', () => {
  it('rejects unrelated or malformed events, and never assumes missing usage is zero', async () => {
    for (const bad of [
      { ...event(), missionId:'other' }, { ...event(), eventType:'mission.changed' },
      { ...event(), payload:'{' }, event({ v:2 }), event({ measuredUtc:'invalid' }),
    ]) {
      vi.mocked(listEvents).mockResolvedValueOnce(page(bad));
      await expect(latestMeter('m')).rejects.toThrow();
    }
    for (const bad of [{inputTokens:null}, {outputTokens:-1}, {cachedTokens:750000}, {outputTokens:'x'}]) {
      vi.mocked(listEvents).mockResolvedValueOnce(page(event(bad)));
      expect((await latestMeter('m'))?.tokens).toBeNull();
    }
    vi.mocked(listEvents).mockResolvedValueOnce(page<ArmadaEvent>());
    expect(await latestMeter('m')).toBeUndefined();
  });

  it('shows cached and uncached amounts, committed output, and a per-task threshold', async () => {
    const app = mount();
    await screen.findByText('首件已验收');
    expect(listEvents).toHaveBeenCalledWith({ filters:{type:'codex.meter',missionId:'m'}, pageSize:1 });
    const card = within(screen.getByRole('article'));
    for (const label of ['比较量 500,000', '累计 Token 720,000', '输入（含缓存）700,000', '缓存 220,000',
      '未缓存输入 480,000', '输出 20,000', '本任务新增 2 张 · 3 轮', '总通过 8 张 · 待处理 4 张',
      '单张比较量 250,000', '最新提交 123abcd', '已达提醒预算']) {
      expect(card.getByText(label)).toBeVisible();
    }
    expect(screen.getByText('已计量 1 / 1 个任务')).toBeVisible();
    const input = card.getByLabelText('提醒预算');
    expect(input).toHaveValue(500000);
    fireEvent.change(input, {target:{value:'0'}});
    fireEvent.click(card.getByText('保存'));
    expect(card.queryByText('已达提醒预算')).toBeNull();
    expect(loadBudget('m')).toBe(0);
    expect(loadBudget('other')).toBe(500000);
    app.unmount();
    mount();
    expect(await screen.findByLabelText('提醒预算')).toHaveValue(0);
    expect(screen.queryByText('已达提醒预算')).toBeNull();
  });

  it('keeps comparison per item undefined until the first accepted item and shows delayed/partial data', async () => {
    vi.mocked(listEvents).mockResolvedValue(page(event({
      measuredUtc:new Date(Date.now()-181000).toISOString(), phase:'offline', blocker:'等待实机',
      offlineFiles:3, stale:true, added:0, duplicates:1, missing:2, invalid:3,
    })));
    mount();
    await screen.findByText('首件未验收');
    expect(screen.queryByText(/单张比较量/)).toBeNull();
    for (const label of ['计量延迟', '采集不完整', '受阻，仍在做离线工作', '等待实机',
      '教师或报告改动 3 个文件', '清单异常 · 重复 1 · 缺失 2 · 无效 3']) {
      expect(screen.getByText(label)).toBeVisible();
    }
  });

  it('keeps full-page totals when filtered and applies each saved budget to its own task', async () => {
    const second = { ...mission, id:'second', title:'采集二' };
    vi.mocked(listMissionSummaries).mockResolvedValue(page(mission,second));
    vi.mocked(listEvents).mockImplementation(async params =>
      page({...event(),missionId:params?.filters?.missionId ?? ''}));
    localStorage.setItem(budgetKey('second'),'600000');
    mount();
    await screen.findByText('已计量 2 / 2 个任务');
    expect(screen.getByText('比较量 1,000,000')).toBeVisible();
    fireEvent.click(screen.getByText('待关注 1'));
    expect(screen.getByText(/采集一/)).toBeVisible();
    expect(screen.queryByText(/采集二/)).toBeNull();
    expect(screen.getByText('比较量 1,000,000')).toBeVisible();
    expect(screen.getByLabelText('提醒预算')).toHaveValue(500000);
  });

  it('can refresh logs while metering is pending, without leaking results to another mission', async () => {
    let finish!: (result: EnumerationResult<ArmadaEvent>) => void;
    vi.mocked(listEvents).mockImplementationOnce(() => new Promise(resolve => { finish = resolve; }))
      .mockRejectedValueOnce(new Error('offline'));
    mount();
    await screen.findByText('Running git');
    vi.mocked(listMissionSummaries).mockResolvedValue(page({...mission,id:'new',title:'采集二'}));
    refresh();
    await screen.findByText('计量读取失败');
    await act(async () => finish(page(event())));
    expect(screen.getByText(/采集二/)).toBeVisible();
    expect(screen.getByText('Running git')).toBeVisible();
    expect(screen.queryByText('首件已验收')).toBeNull();
    expect(screen.getByText('已计量 0 / 1 个任务')).toBeVisible();
  });

  it('notifies once at the threshold across refreshes, transient failures and reloads', async () => {
    const notify = vi.fn();
    vi.stubGlobal('Notification', class {
      static permission = 'granted';
      constructor(title: string, body: NotificationOptions) { notify(title, body); }
    });
    localStorage.setItem('armada.watch.notify','yes');
    localStorage.setItem(budgetKey('m'),'500000');
    const app = mount();
    await waitFor(() => expect(notify).toHaveBeenCalledTimes(1));
    vi.mocked(listEvents).mockRejectedValueOnce(new Error('unavailable'));
    refresh();
    await screen.findByText('计量读取失败，保留上次结果');
    expect(screen.getByText('单张比较量 250,000')).toBeVisible();
    refresh();
    await waitFor(() => expect(screen.queryByText(/计量读取失败/)).toBeNull());
    app.unmount();
    mount();
    await screen.findByText('已达提醒预算');
    expect(notify).toHaveBeenCalledTimes(1);
  });
});
