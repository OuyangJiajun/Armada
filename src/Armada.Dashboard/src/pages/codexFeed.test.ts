import {describe, it, expect, vi} from 'vitest';
import {clean, selectMissions, tail, warning} from './codexFeed';
import {getMissionLogSlice} from '../api/client';
import type {Captain,MissionSummary} from '../types/models';

vi.mock('../api/client',()=>({getMissionLogSlice:vi.fn()}));
const captain={id:'a',lastHeartbeatUtc:new Date(300000).toISOString()} as Captain;
const mission={id:'m',status:'InProgress',captainId:'a',createdUtc:'2026-12-17'} as MissionSummary;
const feed={lines:['> Running git'],total:1,changed:10000};
describe('Codex watch',()=>{
  it('does not report the previous failed attempt as current',()=>{
    const failed={...mission,id:'old',createdUtc:'2026-12-16',status:'Failed'};
    expect(selectMissions(captain,[failed,mission])).toEqual([mission]);
    expect(warning({mission,captain,feed},300001,3)).toBe('疑似停滞');
    expect(warning({mission:failed,captain,feed},300001,3)).toBe('任务失败');
    expect(warning({mission:{...mission,status:'WorkProduced'},captain,feed},900001,3)).toBe('');
  });
  it('reports offline, missing heartbeat, reconnects and recovery',()=>{
    expect(warning({mission,captain,offline:true},300010,3)).toBe('执行机离线');
    expect(warning({mission,captain},500000,3)).toBe('心跳中断');
    expect(warning({mission,captain,feed:{...feed,lines:['Reconnecting... 4/5']}},300010,3)).toBe('正在反复重连');
    expect(warning({mission,captain,feed:{...feed,changed:300000,lines:['> Blocked: file','> Running git']}},300010,3)).toBe('');
  });
  it('reads the tail not the first page and ignores warning chatter',async()=>{
    vi.mocked(getMissionLogSlice).mockResolvedValueOnce({totalLines:302,lines:1,log:'start'})
      .mockResolvedValueOnce({totalLines:302,lines:100,log:'> Running git'})
      .mockResolvedValueOnce({totalLines:303,lines:101,log:'> Running git\n[stderr] WARN'});
    const a=await tail('m');
    expect(getMissionLogSlice).toHaveBeenCalledWith('m',202,110);
    expect((await tail('m',{...a,changed:12})).changed).toBe(12);
  });
  it('masks common credentials',()=>{
    expect(clean('https://a:b@host password=example Authorization: Bearer demo')).toBe('https://***@host password=*** Authorization: ***');
  });
});
