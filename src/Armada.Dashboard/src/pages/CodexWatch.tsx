import { useEffect, useRef, useState } from 'react';
import { Link } from 'react-router-dom';
import { listCaptains, listHarbors, listMissionSummaries, listCliPermissionRequests, getMission } from '../api/client';
import { listAll } from '../api/paging';
import { useWebSocket } from '../context/WebSocketContext';
import { clean, live, selectMissions, tail, warning, type Station } from './codexFeed';
import './CodexWatch.css';

const labels: Record<string,string> = {
  Assigned:'准备目录', Pending:'排队中', InProgress:'运行中', WorkProduced:'已交付', Complete:'已完成',
  Review:'待审核', Failed:'已失败', Cancelled:'已取消', Testing:'测试中', Verifying:'验证中',
};
const clock = (value:number|string) => new Date(value).toLocaleTimeString('zh-CN',{hour12:false});
const key = (row:Station) => row.mission?.id ?? row.captain?.id ?? '';
const short = (line:string) => line.replace(/^> Running ".*?pwsh\.exe" -Command /i,'› ').replace(/^> /,'');
const empty = () => ({lines:[],changed:Date.now(),total:0,unavailable:true});

async function snapshot(prev:Station[]) {
  const [captains,missions,hosts,permissions] = await Promise.all([
    listAll(listCaptains), listAll(listMissionSummaries), listHarbors().catch(()=>null),
    listCliPermissionRequests({status:'Pending'}).catch(()=>null),
  ]);
  const rows:Station[] = [];
  for (const captain of captains.objects.filter(c=>c.runtime.toLowerCase()==='codex')) {
    const own = selectMissions(captain,missions.objects);
    if (!own.length) rows.push({captain});
    for (const mission of own) rows.push({captain,mission});
  }
  for (const mission of missions.objects) {
    if (!mission.captainId && ['Pending','Blocked','Assigned'].includes(mission.status) && !rows.some(r=>key(r)===mission.id))
      rows.push({mission});
  }
  await Promise.all(rows.map(async row=>{
    const {captain:c,mission:m} = row;
    const host = hosts?.find(h=>h.id===c?.launchHarborId);
    row.host = (host ? host.name + ' · ' + host.id.slice(-5) : '') || (c?.launchHarborId ? '远程执行机' : c ? '本机' : '等待分配');
    row.offline = !!host && (!host.enabled || host.connectionStatus!=='Connected');
    if (permissions?.some(p=>p.missionId ? p.missionId===m?.id : p.captainId && p.captainId===c?.id))
      row.trigger = '等待权限审批';
    if (!m) return;
    row.reason = m.failureReason ? clean(m.failureReason) : undefined;
    if (m.status==='Pending') {
      const detail = await getMission(m.id).catch(()=>null);
      if (detail?.assignmentBlocker) {
        row.trigger='等待分配条件';
        row.reason=clean(detail.assignmentBlocker.summary);
      }
      return;
    }
    const old=prev.find(r=>key(r)===m.id && r.mission?.startedUtc===m.startedUtc);
    if (old?.mission?.status===m.status && !live(m.status) && old.feed?.lines.length && !old.feed.unavailable)
      row.feed=old.feed;
    else row.feed=await tail(m.id,old?.feed).catch(()=>({...old?.feed || empty(),unavailable:true}));
  }));
  return {rows, partial:[!hosts && '执行机状态', !permissions && '权限请求'].filter(Boolean).join('、')};
}

function StationCard({row,alert}:{row:Station;alert:string}) {
  const {captain:c,mission:m,feed}=row;
  const [full,setFull]=useState(false);
  const [follow,setFollow]=useState(true);
  const box=useRef<HTMLDivElement>(null);
  const lines=feed?.lines??[];
  const output=lines.filter(s=>s.startsWith('> ') && !/^> (Running |Calling tool |Editing files)/.test(s)).slice(-1)[0];
  const shown=full ? lines : lines.filter(s=>s.trim() && !s.startsWith('[stderr]') && (s.startsWith('> ') || s.startsWith('Reconnecting')));
  useEffect(()=>{
    if (follow && box.current) box.current.scrollTop=box.current.scrollHeight;
  },[feed,follow,full]);
  const status=m ? labels[m.status] || m.status : '空闲';
  return <article className={'cw-card'+(alert?' cw-alert':'')}>
    <header><strong>{c?.name || '未分配任务'}</strong>
      <span className={alert?'cw-danger':m && live(m.status)?'cw-live':''}>{alert || status}</span></header>
    <div className="cw-meta">{row.host} · {c?.lastHeartbeatUtc ? '心跳 '+clock(c.lastHeartbeatUtc) : status}
      {feed && <span> · 日志 {feed.total} 行</span>}</div>
    {m ? <Link to={'/missions/'+m.id} target="_blank">{m.title} ↗</Link> : <div>暂无任务</div>}
    {row.reason && <div className="cw-danger">{row.reason}</div>}
    {alert==='等待权限审批' && <Link to="/inbox" target="_blank">打开待处理事项 ↗</Link>}
    {output && <p title={short(output)}>{short(output)}</p>}
    <div className="cw-output" ref={box} tabIndex={0} onScroll={e=>{
      const el=e.currentTarget;
      setFollow(el.scrollHeight-el.scrollTop-el.clientHeight<20);
    }}>
      {shown.length ? shown.map((line,i)=><div key={i} className={line.startsWith('[stderr]')?'cw-err':line.startsWith('> Running ')?'cw-cmd':''}>
        {full?line:short(line).slice(0,340)}</div>) : feed?.unavailable?'日志暂时不可读':'暂无可显示的输出'}
    </div>
    <footer><button onClick={()=>setFull(!full)}>{full?'显示摘要':'原始日志（最近 100 行）'}</button>
      <button aria-pressed={follow} onClick={()=>setFollow(!follow)}>{follow?'跟随最新 ✓':'回到最新 ↓'}</button></footer>
  </article>;
}

export default function CodexWatch() {
  const [rows,setRows]=useState<Station[]>([]);
  const [error,setError]=useState('');
  const [updated,setUpdated]=useState(0);
  const [minutes,setMinutes]=useState(()=>Number(localStorage.getItem('armada.watch.minutes')) || 3);
  const [only,setOnly]=useState(false);
  const [notify,setNotify]=useState(()=>'Notification' in window && Notification.permission==='granted' && localStorage.getItem('armada.watch.notify')==='yes');
  const [hint,setHint]=useState('');
  const {subscribe}=useWebSocket();
  const refresh=useRef(()=>{});
  const sent=useRef(new Set<string>());
  useEffect(()=>{
    let stopped=false, busy=false, last:Station[]=[];
    async function poll() {
      if(stopped || busy) return;
      busy=true;
      try {
        const next=await snapshot(last);
        if(stopped) return;
        last=next.rows;
        setRows(last);
        setError(next.partial ? '无法读取'+next.partial : '');
        setUpdated(Date.now());
      } catch {
        if(!stopped) setError('监控连接异常，已保留上次结果，请检查服务或登录状态');
      } finally {busy=false;}
    }
    refresh.current=poll;
    void poll();
    const timer=window.setInterval(poll,10000);
    const unsub=subscribe(msg=>{
      if(['mission.changed','cli_permission.requested','mission.waiting_gate_changed','harbor.disconnected'].includes(msg.type)) void poll();
    });
    return ()=>{stopped=true;clearInterval(timer);unsub();};
  },[subscribe]);
  const cards=rows.map(row=>({row,alert:warning(row,updated,minutes)}));
  const problems=cards.filter(item=>item.alert);
  const count=problems.length+(error?1:0);
  useEffect(()=>{
    const title=document.title;
    const root=document.documentElement;
    const attr='data-armada-i18n-title';
    const saved=root.getAttribute(attr);
    document.title=(count?'⚠ '+count+' 项待关注 · ':'')+'Codex 监控';
    root.setAttribute(attr,document.title);
    return ()=>{
      if(saved===null) root.removeAttribute(attr);
      else root.setAttribute(attr,saved);
      document.title=title;
    };
  },[count]);
  useEffect(()=>{
    if(!notify) return;
    const notices=problems.map(({row,alert})=>({id:key(row)+alert,text:(row.captain?.name || '任务')+' · '+alert}));
    if(error) notices.push({id:error,text:error});
    for(const n of notices) if(!sent.current.has(n.id)) {
      try { const toast=new Notification('Armada · 需要关注',{body:n.text,tag:n.id});
        toast.onclick=()=>{window.focus();toast.close();};
      } catch {setNotify(false);setHint('系统通知不可用，请关注标签页标题');}
    }
    sent.current=new Set(notices.map(n=>n.id));
  },[problems,notify,error]);
  async function notifications(){
    if(notify){localStorage.removeItem('armada.watch.notify');setNotify(false);return;}
    try {
      if(!('Notification' in window) || await Notification.requestPermission()!=='granted') throw Error();
      new Notification('Armada · 提醒已开启',{body:'请保持多机监控页面打开'});
      localStorage.setItem('armada.watch.notify','yes');sent.current.clear();setNotify(true);setHint('');
    } catch {setHint('请在浏览器中允许本机站点发送通知');}
  }
  return <section className="cw">
    <header><h1>Codex 多机监控</h1><span className="cw-meta">{updated?'更新于 '+clock(updated):'正在连接'} · 每 10 秒刷新</span></header>
    <div className="cw-actions">
      <button aria-pressed={!only} onClick={()=>setOnly(false)}>全部 {cards.length}</button>
      <button aria-pressed={only} onClick={()=>setOnly(true)}>待关注 {problems.length}</button>
      <label>静默提醒 <select value={minutes} onChange={e=>{localStorage.setItem('armada.watch.minutes',e.target.value);setMinutes(Number(e.target.value));}}>
        {[1,3,5,8,10,15].map(n=><option key={n} value={n}>{n} 分钟</option>)}</select></label>
      <button onClick={notifications}>{notify?'关闭桌面提醒':'开启桌面提醒'}</button>
      <button onClick={()=>refresh.current()}>刷新</button>
      <Link to="/inbox" target="_blank">待处理事项 ↗</Link>
    </div>
    <div className="cw-meta">保持本页打开以接收提醒。静默按心跳或本页观察到的输出计算，长命令也可能触发。只读监控，不调用模型。</div>
    {hint && <div role="status">{hint}</div>}
    {error && <div role="alert" className="cw-danger">{error}</div>}
    {updated>0 && !(only?problems:cards).length && <p>{only?'目前没有待关注项':'暂无可见的 Codex 执行机'}</p>}
    <div className="cw-grid">{(only?problems:cards).map(item=><StationCard key={key(item.row)} {...item}/>)}</div>
  </section>;
}
