import {describe, it, expect, vi} from 'vitest';
import {clean, meterDelayed, selectMissions, tail, totals, warning} from './codexFeed';
import type {Meter} from './codexMeter';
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
    expect(warning({mission,captain,feed},300001,3)).toBe('日志和进展静默');
    expect(warning({mission:failed,captain,feed},300001,3)).toBe('任务失败');
    expect(warning({mission:{...mission,status:'WorkProduced'},captain,feed},900001,3)).toBe('');
  });
  it('counts offline work as progress and still reports explicit blockers',()=>{
    const meter={phase:'offline',added:0,offlineFiles:3,lastProgressUtc:new Date(280000).toISOString()} as Meter;
    expect(warning({mission,captain,feed,meter},300001,3)).toBe('');
    expect(warning({mission,captain,feed,meter:{...meter,blocker:'等待实机'}},300001,3)).toBe('受阻，仍在做离线工作');
    expect(warning({mission,captain,feed,meter:{...meter,phase:'blocked'}},300001,3)).toBe('任务受阻');
    expect(warning({mission,captain,feed,meter},500000,3)).toBe('心跳中断');
  });
  it('warns on noisy output with no substantive progress and respects offline editing',()=>{
    const now=1_800_000, measuredUtc=new Date(now).toISOString();
    const meter={scope:'1-30',phase:'working',lastProgressUtc:new Date(now-900000).toISOString(),measuredUtc} as Meter;
    const row={mission,captain:{...captain,lastHeartbeatUtc:measuredUtc},feed:{...feed,changed:now},meter};
    expect(warning(row,now,3)).toContain('15 分钟');
    expect(warning({...row,meter:{...meter,lastProgressUtc:measuredUtc,phase:'offline'}},now,3)).toBe('');
    expect(warning({...row,meter:{...meter,stale:true}},now,3)).toBe('');
    expect(warning({...row,meter:{...meter,phase:'setup'}},now,3)).toBe('');
  });
  it('counts each mission once and marks old readings only on active work',()=>{
    const meter={measuredUtc:new Date(1000).toISOString(),tokens:{input:10,cached:8,output:6}} as Meter;
    const row={mission,meter};
    const other={mission:{...mission,id:'b',status:'WorkProduced'},meter};
    expect(meterDelayed(row,181000)).toBe(false);
    expect(meterDelayed(row,181001)).toBe(true);
    expect(meterDelayed(other,181001)).toBe(false);
    expect(meterDelayed({mission:{...mission,startedUtc:meter.measuredUtc}},181001)).toBe(true);
    expect(totals([row,row,other,{captain},{mission:{...mission,id:'c'}}],181001))
      .toEqual({missions:3,measured:2,incomplete:1,tokens:{input:20,cached:16,output:12}});
    expect(totals([{mission}],181001).tokens).toBeNull();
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
