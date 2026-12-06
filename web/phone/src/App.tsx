import {useEffect,useRef,useState,useSyncExternalStore,type PointerEvent as ReactPointerEvent} from 'react';
import {vision,defaultVision} from './vision';
import {APP_VERSION} from './protocol';
import {deviceTime,elapsedTime,reviewTime,firstTimedFrameIndex,referenceDiagnostics} from './manual-time.mjs';
import {recordingCadence} from './capture-policy.mjs';
import {offlineAnalysis,saveManualCandidate} from './offline-analysis';
import {link} from './link';import {CameraCapture} from './capture';import {frameTimes,presentedFrame} from './frame-index';
import {listClips,listOutbox,listVision,patchClip,saveOutbox,videoBlob} from './storage';import {id,nowUs,allCaptured,formatTime,type Clip,type Submission,type HeatView} from './types';
function CameraIcon(){return <svg aria-hidden="true" viewBox="0 0 24 24" fill="none" stroke="currentColor" strokeWidth="1.6"><path d="M4 7h4l2-3h4l2 3h4v13H4z"/><circle cx="12" cy="13" r="4"/></svg>;}
export default function App(){
 const connection=useSyncExternalStore(link.subscribe,link.snapshot);const modelStatus=useSyncExternalStore(vision.subscribe,vision.snapshot);const [detection,setDetection]=useState(defaultVision);const [phase,setPhase]=useState('idle');const [,render]=useState(0);
 const job=useSyncExternalStore(offlineAnalysis.subscribe,offlineAnalysis.snapshot);const [scanFrom,setScanFrom]=useState('0'),[scanTo,setScanTo]=useState('');const [queueState,setQueueState]=useState('');const [queueErrors,setQueueErrors]=useState<string[]>([]);
 const [clip,setClip]=useState<Clip>();const clipRef=useRef<Clip|undefined>(undefined);const [movieUrl,setMovieUrl]=useState('');const urlRef=useRef('');
 const live=useRef<HTMLVideoElement>(null),movie=useRef<HTMLVideoElement>(null),stage=useRef<HTMLDivElement>(null);
 const [dimensions,setDimensions]=useState({width:350,height:262.5}),[frames,setFrames]=useState<number[]>([]),[index,setIndex]=useState(0);
 const [selected,setSelected]=useState<{mediaUs:number;image:Blob}>(),[busy,setBusy]=useState(false);const generation=useRef(0),initializedMovie=useRef(''),initialFrame=useRef(0);
 const [line,setLine]=useState(.5),[zoom,setZoom]=useState(1),[pan,setPan]=useState({x:0,y:0});const pointer=useRef<{x:number;y:number}|undefined>(undefined);
 const [targetFps,setTargetFps]=useState(120),[delayMs,setDelayMs]=useState('0');
 const [modal,setModal]=useState<'settings'|'recovery'|null>(null),[savedClips,setSavedClips]=useState<Clip[]>([]),[secret,setSecret]=useState(''),[runnerId,setRunnerId]=useState('');const dialog=useRef<HTMLDialogElement>(null);
 const camera=useRef<CameraCapture|null>(null);
 if(!camera.current)camera.current=new CameraCapture(next=>{setPhase(next);if(next==='review'&&camera.current?.clip)void loadClip(camera.current.clip).catch(report);},()=>render(v=>v+1));
 const active=connection.snapshot?.currentHeat,recording=phase==='recording',reviewing=phase==='review';
 const group=reviewing?clip?.view:active;const settings=camera.current.settings();
 useEffect(()=>{if(connection.connected)void vision.load().catch(report);},[connection.connected]);
 function report(error:unknown){link.notify(error instanceof Error?error.message:String(error));setBusy(false);}
 useEffect(()=>{void link.initialize().catch(report);void offlineAnalysis.restore().catch(report);const hidden=()=>{if(document.hidden){camera.current?.stop(true);void offlineAnalysis.pause('user');}};const leaving=(e:BeforeUnloadEvent)=>{if(camera.current?.recorder?.state==='recording'){e.preventDefault();e.returnValue='';}};
  document.addEventListener('visibilitychange',hidden);window.addEventListener('beforeunload',leaving);return()=>{document.removeEventListener('visibilitychange',hidden);window.removeEventListener('beforeunload',leaving);};
 },[]);
 useEffect(()=>{if(!active)return;const current=camera.current?.clip;if(current?.heatId===active.heat.id&&camera.current?.recorder?.state==='recording'){current.view=structuredClone(active);if(active.heat.recordingId===current.id)current.registrationPending=false;void patchClip(current.id,{view:current.view,registrationPending:current.registrationPending}).catch(report);if(active.heat.state==='closed')camera.current?.stop(true);}
  if(clipRef.current?.heatId===active.heat.id){const next={...clipRef.current,view:structuredClone(active)};clipRef.current=next;setClip(next);}
 },[active]);
 useEffect(()=>{const current=camera.current?.clip;if(!current||camera.current?.recorder?.state!=='recording')return;const stop=connection.snapshot?.recordingStopRequests?.some(r=>r.heatId===current.heatId&&(!r.recordingId||r.recordingId===current.id));if(stop)camera.current?.stop(!current.view||!allCaptured(current.view));},[connection.snapshot]);
 useEffect(()=>{const update=async()=>{const visual=await listVision(),reviews=await listOutbox(),clips=await listClips(),items=[...visual,...reviews];setQueueState(`本机待传 ${items.filter(v=>!v.complete&&!v.blocked).length} · 冲突保留 ${items.filter(v=>v.blocked==='conflict').length} · 已传待核验 ${visual.filter(v=>v.complete&&v.verificationState!=='verified').length}`);setQueueErrors([...new Set([...items,...clips].filter(v=>v.error).map(v=>`${v.id.slice(0,8)}：${v.error}`))]);};void update().catch(report);const timer=setInterval(()=>void update().catch(report),3000);return()=>clearInterval(timer);},[]);
 useEffect(()=>{if(!stage.current)return;const observer=new ResizeObserver(entries=>{const r=entries[0].contentRect;setDimensions({width:r.width,height:r.height});});observer.observe(stage.current);return()=>observer.disconnect();},[]);
 useEffect(()=>{if(modal)dialog.current?.showModal();else dialog.current?.close();},[modal]);
 useEffect(()=>()=>{if(urlRef.current)URL.revokeObjectURL(urlRef.current);},[]);
 async function loadClip(next:Clip){
  const ticket=++generation.current;
  setBusy(true);setSelected(undefined);setFrames([]);setZoom(1);setPan({x:0,y:0});
  if(next.heatId&&connection.connected){try{next.view=await link.api(`/api/heats/${next.heatId}`) as HeatView;}catch{/* Offline snapshot remains available. */}}
  if(ticket!==generation.current)return;
  clipRef.current=next;setClip(next);setRunnerId(next.view?.runs[0]?.id??'');setPhase('review');
  const blob=await videoBlob(next);if(ticket!==generation.current)return;if(urlRef.current)URL.revokeObjectURL(urlRef.current);const url=URL.createObjectURL(blob);urlRef.current=url;setMovieUrl(url);
  const times=await frameTimes(blob);if(ticket!==generation.current)return;const cadence=recordingCadence(times,next.targetFps??next.fps);next={...next,cadence};clipRef.current=next;setClip(next);await patchClip(next.id,{cadence});if(ticket!==generation.current)return;
  initialFrame.current=firstTimedFrameIndex(next,times);setFrames(times);setIndex(initialFrame.current);setScanFrom('0');setScanTo(times.at(-1)?.toFixed(6)??'');setBusy(false);link.notify(`已建立 ${times.length} 个视频时间点${initialFrame.current?'；已定位起跑后画面':''}；选帧更正需重新核验帧时间映射`);
  if(next.heatId&&connection.connected)void link.api('/api/recording-time-diagnostics',{method:'POST',headers:{'Content-Type':'application/json'},body:JSON.stringify({heatId:next.heatId,recordingId:next.id,...referenceDiagnostics(next),cadence})}).catch(()=>{});
 }
 async function seek(frame:number){
  if(!movie.current||!frames.length)return;const target=Math.max(0,Math.min(frame,frames.length-1));setSelected(undefined);setBusy(true);setIndex(target);const ticket=++generation.current;
  try{const actual=await presentedFrame(movie.current,frames[target]);if(ticket!==generation.current)return;const t=actual.mediaUs/1e6;const nearest=frames.reduce((best,value,i)=>Math.abs(value-t)<Math.abs(frames[best]-t)?i:best,0);
   if(Math.abs(frames[nearest]-t)>.1)throw new Error('呈现帧与索引不一致，请重试');setIndex(nearest);setSelected(actual);
  }catch(error){if(ticket===generation.current)report(error);}finally{if(ticket===generation.current)setBusy(false);}
 }
 function initializeMovie(){if(movieUrl&&frames.length&&movie.current&&movie.current.currentSrc===movieUrl&&movie.current.readyState>=2&&initializedMovie.current!==movieUrl){initializedMovie.current=movieUrl;void seek(initialFrame.current);}}
 useEffect(()=>{initializeMovie();},[movieUrl,frames.length]);
 async function startManual(){
  if(busy||recording)return;
  try{
   if(!active)throw new Error('请先在电脑创建组次');
   if(!connection.connected)throw new Error('请先恢复电脑连接，再手动开启本组录像');
   if(active.heat.state==='closed'||active.heat.recordingStopped)throw new Error('本组已结束录像，请恢复原片或新建组次');
   if((await listClips()).some(c=>c.heatId===active.heat.id))throw new Error('本组已有原片，请使用恢复本机录像，不会覆盖');
   const correction=Number(delayMs);if(!Number.isFinite(correction)||Math.abs(correction)>2000)throw new Error('试验校正需在±2000ms内');
   setBusy(true);await camera.current!.prepareRecording(live.current!,targetFps);await camera.current!.start(active,live.current!,{...detection,lineX:line},Math.round(correction*1000),targetFps);
  }catch(error){camera.current!.closePreview();if(camera.current!.recorder?.state!=='recording')setPhase('idle');report(error);}finally{setBusy(false);}
 }
 function stop(){const view=camera.current?.clip?.view;const early=!view||!allCaptured(view);if(early&&!window.confirm('仍有选手或终点事件待处理。现在结束将标记录像可能不完整，Timy3 仍继续计时。确认结束录像？'))return;camera.current?.stop(early);}
 async function confirm(){
  try{
   const current=clipRef.current;if(!current?.heatId||!current.view||!selected)throw new Error('请选择本组录像和过线画面；旧版录像仅供导出');
   const run=current.view.runs.find(r=>r.id===runnerId);if(!run)throw new Error('请选择截图所属选手');setBusy(true);
   const image=await createImageBitmap(selected.image),canvas=document.createElement('canvas');canvas.width=image.width;canvas.height=image.height;
   const ctx=canvas.getContext('2d')!;ctx.drawImage(image,0,0);image.close();ctx.strokeStyle='#ff4545';ctx.lineWidth=2;ctx.beginPath();ctx.moveTo(canvas.width*line,0);ctx.lineTo(canvas.width*line,canvas.height);ctx.stroke();
   const screenshot=await new Promise<Blob>((resolve,reject)=>canvas.toBlob(blob=>blob?resolve(blob):reject(new Error('截图失败')),'image/jpeg',.95));
   const pending=(await listOutbox()).filter(item=>item.payload.heatId&&item.payload.runId===runnerId&&!item.blocked);
   const revision=Math.max(run.reviews?.length??0,...pending.map(item=>item.payload.expectedReviewRevision+1));
   const timing=reviewTime(current,selected.mediaUs,Math.round(frames[0]*1e6));
   const payload:Submission={requestId:id(),heatId:current.heatId,runId:runnerId,recordingId:current.id,deviceId:link.deviceId,expectedReviewRevision:revision,
    framePtsUs:selected.mediaUs,finishLine:line,evidenceId:id(),visionEventId:run.visionEventId??'',note:`裁判逐帧确认 #${index+1}；视频时间估算需核验`,timingEvidence:timing.evidence};
   const metadata=new Blob([JSON.stringify({heatId:current.heatId,recordingId:current.id,runId:runnerId,framePtsUs:selected.mediaUs,finishLine:line,videoMime:current.mime,manualTimingPreview:timing,timingDiagnostics:referenceDiagnostics(current),captureTimestampVerified:false})],{type:'application/json'});
   await saveOutbox({id:payload.requestId,clipId:current.id,payload,image:screenshot,metadata,complete:false,created:Date.now()});
   link.notify(`号码 ${run.athlete.bib} 已保存在本机${timing.elapsedUs==null?'；时间对应待核验':`；估算总用时 ${elapsedTime(timing.elapsedUs,current.view.heat.profile)} 秒，待电脑核验`}；恢复连接后自动补传`);void link.retry();
  }catch(error){report(error);}finally{setBusy(false);}
 }
 async function recovery(){try{setSavedClips(await listClips());setModal('recovery');}catch(error){report(error);}}
 function returnCamera(){generation.current++;camera.current!.closePreview();camera.current!.clip=undefined;clipRef.current=undefined;setClip(undefined);setSelected(undefined);setFrames([]);setMovieUrl('');setPhase('idle');setBusy(false);link.notify('相机已关闭；选手接近终点时再手动开启相机并录像');}
 const ratio=(reviewing?clip!.width:settings?.width??4)/(reviewing?clip!.height:settings?.height??3),mediaWidth=Math.min(dimensions.width,dimensions.height*ratio),mediaHeight=mediaWidth/ratio;
 const move=(e:ReactPointerEvent)=>{if(zoom>1&&pointer.current){setPan(p=>({x:p.x+e.clientX-pointer.current!.x,y:p.y+e.clientY-pointer.current!.y}));pointer.current={x:e.clientX,y:e.clientY};}};
 const canCapture=connection.connected&&!!active&&!active.heat.recordingStopped&&active.heat.state!=='closed'&&
  (active.heat.state!=='pending'||active.heat.acceptingFinishes)&&!busy;
 const packet=connection.deviceClock,device=packet?.reading;
 const clockFresh=!!packet&&connection.connected&&nowUs()-packet.receivedClientUs<3e6&&!!connection.clock&&Math.abs(nowUs()+connection.clock.offsetUs-packet.reading.hostUs)<3e6;
 const manual=reviewing?reviewTime(clip,selected?.mediaUs,frames.length?Math.round(frames[0]*1e6):undefined):undefined;
 const recordingOrigin=recording?reviewTime(camera.current?.clip,0,0):undefined;
 return <div className="app"><header><span className="brand">终点相机 · v{APP_VERSION}</span><span className={`connection ${connection.connected?'online':''}`}><i/>{connection.connected?'电脑已连接':'电脑未连接'}</span></header><main>
  {connection.updateAvailable&&<p className="notice">电脑与网页版本不同；请在结束录像后刷新页面，本机文件保留。{!recording&&<button onClick={()=>location.reload()}>刷新网页</button>}</p>}
  <section className="intro"><h1>{group?`${group.heat.name} · ${group.runs.length} 人`:'等待电脑创建组次'}</h1><p>{reviewing?'逐人复核躯干过线帧，更正追加版本':recording?'请持续拍摄至最后一人过线':active?.heat.start?'Timy3 已起跑，接近终点时手动开启相机': '先在电脑发令，选手接近终点时再开启相机'}</p></section>
  <section className="timy-panel" aria-label="Timy3 手机时间"><span>Timy3 最新设备时间</span><strong>{deviceTime(device?.deviceTimeUs)}</strong><small>{clockFresh?'USB约每秒更新 · 不在报文间补走':device?'设备时间未更新或同步中 · 数字已保持':'等待电脑传送设备时间'}</small><div><span>本组起跑</span><b>{deviceTime(group?.heat.start?.deviceTimeUs)}</b></div>{recording&&<div><span>录像首帧对应（估算）</span><b>{deviceTime(recordingOrigin?.finishDeviceTimeUs)}</b></div>}</section>
  <div className="stage" ref={stage}><div className="media-content" style={{width:mediaWidth,height:mediaHeight,transform:`translate(${pan.x}px,${pan.y}px) scale(${zoom})`}} onPointerDown={e=>{if(zoom>1){pointer.current={x:e.clientX,y:e.clientY};e.currentTarget.setPointerCapture(e.pointerId);}}} onPointerMove={move} onPointerUp={()=>{pointer.current=undefined;}}>
   <video ref={live} autoPlay muted playsInline hidden={reviewing}/><video ref={movie} src={movieUrl||undefined} muted playsInline preload="auto" hidden={!reviewing} onLoadedData={initializeMovie}/>{(recording||reviewing||settings)&&<span className="finish-line" style={{left:`${line*100}%`}}/>}{!reviewing&&settings&&<span className="detection-region" style={{left:`${detection.left*100}%`,right:`${(1-detection.right)*100}%`,top:`${detection.top*100}%`,bottom:`${(1-detection.bottom)*100}%`}}/>}</div>
   {phase==='idle'&&<div className="empty-camera"><CameraIcon/><span>{camera.current?.opening?'正在请求相机，请查看Safari权限提示…':'相机尚未开启'}</span></div>}{recording&&<span className="recording-indicator"><b/>整组录像中</span>}
  </div>
  {camera.current?.issue&&<p className="notice" role="alert" aria-label="相机开启错误">{camera.current.issue}</p>}
  {!recording&&!reviewing&&settings&&<p className="notice" aria-label="相机预览能力">普通预览：相机报告 {settings.frameRate??'未知'}fps · 浏览器能力上限 {camera.current?.capabilityFps??'未知'}fps；录像目标仍为{targetFps}fps，开始录像前单独验证。</p>}
  <div className="diagnostics"><span>相机报告 <strong>{settings?.frameRate??clip?.fps?`${Math.round(settings?.frameRate??clip!.fps)} fps`:'—'}</strong></span><span>网络 RTT <strong>{connection.clock?`${(connection.clock.rttUs/1000).toFixed(1)} ms`:'—'}</strong></span></div>
  {connection.previewStatus&&<p className="notice" aria-label="电脑预览状态">{connection.previewStatus}</p>}
  {clip?.cadence&&<p className="notice" aria-label="原片帧率核验">原片时间戳：平均 {clip.cadence.averageFps?.toFixed(1)??'未知'} fps · 目标 {clip.cadence.target} fps · 最大间隔 {clip.cadence.maxGapMs?.toFixed(2)??'未知'} ms。{clip.cadence.reason}</p>}
  {!recording&&!reviewing&&<section className="vision-settings" aria-label="录像采集模式"><label>录像帧率<select aria-label="录像帧率" value={targetFps} disabled={busy} onChange={e=>{camera.current!.closePreview();setPhase('idle');setTargetFps(Number(e.target.value));}}><option value="120">120fps（必须满足）</option><option value="60">60fps（明确降级测试）</option><option value="30">30fps（明确降级测试）</option></select></label><label>固定延迟校正（试验，ms）<input aria-label="固定延迟校正毫秒" type="number" min="-2000" max="2000" step="0.001" value={delayMs} disabled={busy} onChange={e=>setDelayMs(e.target.value)}/></label><p>正数从视频估算中扣除，未知保持0。开始录像后锁定，原始值另存；不改变正式成绩。</p></section>}
  <section className="vision-settings" aria-label="有线时间诊断"><button disabled={!connection.connected||connection.timingProbe?.running} onClick={()=>void link.runTimingProbe().catch(report)}>{connection.timingProbe?.running?'采样中（约7秒）…':'采样连接延迟与波动'}</button>{connection.timingProbe&&!connection.timingProbe.running&&<p role="note">{connection.timingProbe.error??`${connection.timingProbe.samples}次采样 · RTT P95 ${((connection.timingProbe.p95RttUs??0)/1000).toFixed(2)}ms · 映射波动 ${((connection.timingProbe.offsetSpreadUs??0)/1000).toFixed(2)}ms · USB映射波动 ${connection.timingProbe.usbMappingSpreadUs==null?'样本不足':(connection.timingProbe.usbMappingSpreadUs/1000).toFixed(2)+'ms'}。${connection.timingProbe.note}`}</p>}<p>使用USB网络时从电脑选择USB地址配对；采样不自动认定连接方式，也不把往返时间的一半当固定校正。</p></section>
  <p className="notice" role="note">{modelStatus}</p><button className="model-retry" onClick={()=>void vision.retryModel().catch(report)}>重试模型（不停止录像）</button>
  {job&&<section className="offline-progress" aria-label="原片补检状态"><strong>原片补检 · {job.state==='running'?'进行中':job.state==='complete'?'已完成':job.pauseReason==='live'?'为本组录像暂停':job.state==='error'?'异常待重试':'已暂停'}</strong><p>{job.processed} / {job.total} 帧 · {job.error||'只生成待复核候选，不从文件时间推算正式用时'}</p>{job.state==='running'?<button onClick={()=>void offlineAnalysis.pause().catch(report)}>暂停补检</button>:job.state!=='complete'&&<button disabled={recording} onClick={()=>void offlineAnalysis.resume().catch(report)}>继续补检</button>}</section>}

  {!recording&&!reviewing&&<details className="vision-settings" open><summary>终点躯干检测设置（开始录像后锁定）</summary><label>终点参考线<input type="range" aria-label="检测终点线" min="0.06" max="0.94" step="0.001" value={line} onChange={e=>setLine(Number(e.target.value))}/></label><label>通过方向<select value={detection.direction} onChange={e=>setDetection(v=>({...v,direction:Number(e.target.value)}))}><option value="1">从左向右</option><option value="-1">从右向左</option></select></label><label>检测区域顶部<input type="range" min="0" max="0.5" step="0.01" value={detection.top} onChange={e=>setDetection(v=>({...v,top:Number(e.target.value)}))}/></label><label>检测区域底部<input type="range" min="0.51" max="1" step="0.01" value={detection.bottom} onChange={e=>setDetection(v=>({...v,bottom:Number(e.target.value)}))}/></label><label><input type="checkbox" checked={detection.fixedSide} onChange={e=>setDetection(v=>({...v,fixedSide:e.target.checked}))}/>手机已固定在终点线延长线上侧拍</label></details>}
  {reviewing?<section className="review-controls">
   {clip?.earlyStop&&<p className="precision">录像提前结束，证据可能不完整；设备计时仍保留</p>}
   <label className="review-athlete">截图所属选手<select aria-label="截图所属选手" value={runnerId} onChange={e=>setRunnerId(e.target.value)}>{clip?.view?.runs.map(r=><option key={r.id} value={r.id}>{r.athlete.bib} · {r.athlete.name} · {formatTime(r,clip.view!.heat)}{r.elapsedUs==null?'':' s'}</option>)}</select></label>
   <div className="frame-label">{busy?'正在读取画面…':selected?`帧 ${index+1} / ${frames.length} · ${(selected.mediaUs/1e6).toFixed(4)} s`:`已索引 ${frames.length} 帧，选择画面`}</div>
   <input aria-label="视频帧" type="range" min="0" max={Math.max(0,frames.length-1)} value={index} disabled={busy||!frames.length} onChange={e=>{setIndex(Number(e.target.value));setSelected(undefined);}} onPointerUp={()=>void seek(index)} onKeyUp={()=>void seek(index)}/>
   <div className="frame-actions"><button onClick={()=>void seek(index-1)} disabled={busy||index===0}>上一帧</button><button onClick={()=>void seek(index+1)} disabled={busy||index>=frames.length-1}>下一帧</button><button onClick={()=>setZoom(z=>z>=4?1:z+.5)}>{zoom>=4?'还原':'放大'}</button></div>
   <label className="line-control">终点参考线<input aria-label="终点参考线" type="range" min="0" max="1" step="0.001" value={line} onChange={e=>setLine(Number(e.target.value))}/></label>
   <section className="manual-timing" aria-label="手动撞线计时"><p>所选撞线画面 · 人工复核</p><div><span>起跑设备时刻</span><b>{deviceTime(clip?.view?.heat.start?.deviceTimeUs)}</b></div><div><span>校正前撞线估算</span><b>{deviceTime(manual?.uncorrectedFinishDeviceTimeUs)}</b></div><div><span>试验固定校正</span><b>{((clip?.delayCorrectionUs??0)/1000).toFixed(3)} ms</b></div><div><span>撞线设备时刻（估算）</span><b>{deviceTime(manual?.finishDeviceTimeUs)}</b></div><div><span>总用时（估算）</span><strong>{elapsedTime(manual?.elapsedUs,clip?.view?.heat.profile)}{manual?.elapsedUs==null?'':' 秒'}</strong></div><small>{manual?.reason}。估算与截图一起保存，待核验，不自动改变已采用成绩。</small></section>
   <button className="primary" onClick={()=>void confirm()} disabled={!selected||busy||!runnerId}>保存此人的过线证据</button>
   {clip?.view?.heat.finishAuthority==='camera-primary'&&<><button className="secondary" disabled={busy||index<1||index>=frames.length-1} onClick={()=>{setBusy(true);void saveManualCandidate(clip,frames,index,line).then(()=>link.notify('人工候选已保存；无有效时钟映射，不生成正式用时')).catch(report).finally(()=>setBusy(false));}}>将此帧保存为人工候选（待复核）</button><details className="offline-controls"><summary>重新检测原片（不打开相机）</summary><label>开始秒<input aria-label="补检开始秒" type="number" min="0" step="0.1" value={scanFrom} onChange={e=>setScanFrom(e.target.value)}/></label><label>结束秒<input aria-label="补检结束秒" type="number" min="0" step="0.1" value={scanTo} onChange={e=>setScanTo(e.target.value)}/></label><button disabled={busy||!clip.complete||job?.state==='running'} onClick={()=>void offlineAnalysis.start(clip,Math.round(Number(scanFrom)*1e6),Math.round(Number(scanTo)*1e6)).catch(report)}>开始原片补检</button><p>逐帧处理，可暂停或续检；开始新组录像时自动让出资源。缺少采集时钟的结果始终待复核。</p></details></>}
   <a className="download" href={movieUrl} download={`${clip?.view?.heat.name??'旧版录像'}.${clip?.mime.includes('webm')?'webm':'mp4'}`}>导出整组原片</a><button className="secondary" onClick={returnCamera}>返回相机，准备下一组</button>
  </section>:<div className="capture-actions"><button className="primary" onClick={recording?stop:()=>void startManual()} disabled={recording?busy:!canCapture}>{recording?'结束整组录像':'开启相机并录像'}</button>{!recording&&<button className="secondary" disabled={busy} onClick={()=>{if(phase==='preview'){camera.current!.closePreview();setPhase('idle');}else{setBusy(true);void camera.current!.open(live.current!,targetFps,'preview').catch(report).finally(()=>setBusy(false));}}}>{phase==='preview'?'关闭预览相机':'手动预览并校准终点线'}</button>}<p className="camera-policy">相机默认关闭；可手动预览校准，开始录像后锁定设置。Timy3 C1 独立保存备份，裁判确认后才能采用。</p></div>}
  {group?.heat.evidenceIncomplete&&<p className="notice" role="note">{group.heat.recordingNote||'本组录像证据可能不完整，请核查是否漏拍。'}</p>}
  {group?.heat.visionEvents&&<section className="group-list" aria-label="视频过线候选"><p>视频躯干过线候选 · 电脑匹配号码</p>{group.heat.visionEvents.map(v=><div key={v.id}><span>{v.runId?'已绑定':'待匹配'} · {v.eligible?'已核验':v.reasons.join('；')}</span><strong>{v.estimatedElapsedUs==null?'待映射':`${(v.estimatedElapsedUs/1e6).toFixed(4)} s`}</strong></div>)}</section>}
  {group&&<section className="group-list" aria-label="本组设备成绩"><p>当前采用成绩 · 视频候选与光电门备份分别保存</p>{group.runs.map(r=><div key={r.id}><span>{r.athlete.bib} · {r.athlete.name}</span><strong>{formatTime(r,group.heat)}{r.elapsedUs==null?'':' s'}</strong></div>)}</section>}
  {group&&group.runs.some(r=>r.reviews.some(v=>v.timing))&&<section className="group-list" aria-label="人工复核估算记录"><p>人工复核总用时 · 待核验</p>{group.runs.map(r=>{const result=r.reviews.at(-1)?.timing;return result?<div key={r.id}><span>{r.athlete.bib} · {r.athlete.name} · 复核 v{r.reviews.at(-1)!.revision}</span><strong>{elapsedTime(result.elapsedUs,group.heat.profile)}{result.elapsedUs==null?'':' 秒'}</strong></div>:null;})}</section>}
  <div className="utilities"><button onClick={()=>void recovery()} disabled={recording}>恢复本机录像</button><button onClick={()=>setModal('settings')} disabled={recording}>连接设置</button></div>
  <p className="notice" aria-label="文件补传状态">{queueState}</p>{queueErrors.length>0&&<details className="notice"><summary>待处理记录与冲突原因（本机文件保留）</summary>{queueErrors.map(text=><p key={text}>{text}</p>)}</details>}<button className="model-retry" disabled={recording} onClick={()=>void link.retryVerification(true).catch(report)}>重新核验已上传原片</button>
  {connection.status&&<p className="notice" role="status">{connection.status}</p>}<p className="precision">视频主计时 · 无实测达标配置时自动确认关闭 · 光电门仅经裁判确认作为备份</p>
 </main><dialog ref={dialog} onCancel={()=>setModal(null)} onClick={e=>{if(e.target===dialog.current)setModal(null);}}><div className="dialog-body"><div className="dialog-title"><h2>{modal==='recovery'?'本机整组录像':'连接设置'}</h2><button onClick={()=>setModal(null)} aria-label="关闭">×</button></div>
  {modal==='recovery'?<div className="saved-list">{savedClips.length?savedClips.map(c=><button key={c.id} onClick={()=>{setModal(null);void loadClip(c).catch(report);}}><strong>{c.view?.heat.name??`旧版 · ${c.run?.athlete.name??'录像'}`}</strong><small>{new Date(c.created).toLocaleString()} · {c.complete?'已封装':'分片待恢复'}</small></button>):<p>本机还没有录像</p>}</div>:<form onSubmit={e=>{e.preventDefault();void link.pair(secret).then(()=>setModal(null)).catch(report);}}><p>扫描电脑二维码配对，首次需完成本机 HTTPS 证书信任。请保持页面前台，整组结束后再停录像。</p><label>配对码<input value={secret} onChange={e=>setSecret(e.target.value)} autoComplete="off"/></label><button className="primary" type="submit">连接电脑</button><button className="secondary" type="button" onClick={()=>{void link.retry();setModal(null);}}>重试证据与整组原片补传</button><a className="download" href="/setup">打开证书安装指引</a></form>}
 </div></dialog></div>;
}
