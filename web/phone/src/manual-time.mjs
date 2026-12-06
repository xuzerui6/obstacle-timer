import {estimateClock} from './clock.mjs';
const referenceCache=new WeakMap();
function referencesFor(clip){
 const originals=clip?.timeReferences??[];const cached=referenceCache.get(originals);
 if(cached?.length===originals.length)return cached.refs;
 const pool=new Map();
 for(const r of originals)for(const s of r.samples??[])pool.set(`${r.sessionId}|${r.pageClockId}|${s.id}`,{session:r.sessionId,page:r.pageClockId,sample:s});
 const normalized=originals.map(original=>{
  const r={...original};
  if(!Number.isFinite(r.clientUs)||r.clientUs<=0||r.clientUs>r.callbackClientUs||r.callbackClientUs-r.clientUs>2e6){
   r.originalClientUs=r.clientUs;r.clientUs=r.callbackClientUs;r.source='rvfc-callback-estimate';r.clockIssue='原帧时间不在页面时钟内，按已保存回调时间估算';
  }
  if(!r.map||!Number.isFinite(r.map.offsetUs)){
   const samples=[...pool.values()].filter(p=>p.session===r.sessionId&&p.page===r.pageClockId&&Math.abs(p.sample.t4-r.clientUs)<=60e6).map(p=>p.sample)
    .sort((a,b)=>Math.abs(a.t4-r.clientUs)-Math.abs(b.t4-r.clientUs)).slice(0,20);
   try{r.map=estimateClock(r.sessionId,samples);r.samples=samples;r.clockIssue=r.clockIssue||'使用本段录像保存的邻近同步样本恢复映射';}catch{/* Missing signed samples cannot be invented. */}
  }
  return r;
 });
 referenceCache.set(originals,{length:originals.length,refs:normalized});return normalized;
}
export function referenceDiagnostics(clip){
 const raw=clip?.timeReferences??[],refs=referencesFor(clip),sources={};for(const r of raw)sources[r.source]=(sources[r.source]??0)+1;
 return {references:raw.length,mapped:refs.filter(r=>r.map&&r.samples?.length>=5).length,anchored:refs.filter(r=>r.device?.id).length,sources,
  first:raw.slice(0,3).map(r=>({source:r.source,mediaUs:r.mediaUs,clientUs:r.clientUs,callbackClientUs:r.callbackClientUs,samples:r.samples?.length??0,mapOffsetUs:r.map?.offsetUs,rawCaptureUs:r.rawCaptureUs,rawPresentationUs:r.rawPresentationUs})),issue:clip?.timeReferenceIssue};
}
export function deviceTime(us){
 if(!Number.isFinite(us)||us<0||us>=86400e6)return '—';
 return [Math.floor(us/36e8),Math.floor(us/6e7)%60,Math.floor(us/1e6)%60].map(v=>String(v).padStart(2,'0')).join(':')+'.'+String(Math.floor(us/1e4)%100).padStart(2,'0');
}
export function elapsedTime(us,profile={unitUs:10000,rounding:'cut'}){
 if(!Number.isFinite(us)||us<0)return '—';const q=profile.unitUs,r=us%q;
 const rounded=(Math.floor(us/q)+(profile.rounding==='up'&&r>0||profile.rounding==='round'&&r*2>=q?1:0))*q;
 return (rounded/1e6).toFixed(Math.round(Math.log10(1e6/q)));
}
export function reviewTime(clip,framePtsUs,originalOriginPtsUs){
 const missing=(reason,finishDeviceTimeUs=undefined)=>({reason,quality:'时间对应待核验',finishDeviceTimeUs,uncorrectedFinishDeviceTimeUs:undefined,delayCorrectionUs:clip?.delayCorrectionUs??0,elapsedUs:undefined,evidence:undefined}),start=clip?.view?.heat?.start,refs=referencesFor(clip);
 if(!start)return missing('缺少本组 Timy3 起跑事件');
 if(!refs?.length)return missing('此录像没有采集时保存的计时器时间对应');
 if(!Number.isSafeInteger(framePtsUs)||!Number.isSafeInteger(originalOriginPtsUs)||framePtsUs<originalOriginPtsUs)return missing('请先选择有效视频帧');
 const liveOriginMediaUs=refs[0].mediaUs;
 if(!refs.some(r=>r.device?.id))return missing('录像没有保存设备时间锚点；原片保留');
 if(!refs.some(r=>r.map&&r.samples?.length>=5))return missing('录像没有可核验的网络同步样本；原片保留，不能补造用时');
 let beforeStart;
 const ordered=refs.filter(r=>r.device&&r.map&&r.samples?.length>=5).sort((a,b)=>Math.abs(framePtsUs-originalOriginPtsUs-(a.mediaUs-liveOriginMediaUs))-Math.abs(framePtsUs-originalOriginPtsUs-(b.mediaUs-liveOriginMediaUs)));
 for(const ref of ordered){
  const device=ref.device,map=ref.map,session=clip.view.heat.sessionId;
  if(!device.id||!['rvfc-captureTime','rvfc-presentationTime','rvfc-callback-estimate'].includes(ref.source)||ref.sessionId!==session||device.sessionId!==session||map.sessionId!==session||device.deviceId!==start.deviceId||device.connectionId!==start.connectionId||device.source!==start.source)continue;
  if(device.hostUs>=start.hostUs&&device.deviceTimeUs<start.deviceTimeUs||device.hostUs<start.hostUs&&device.deviceTimeUs-start.deviceTimeUs>3e6)continue;
  const hostUs=Math.round(ref.clientUs+map.offsetUs),delta=framePtsUs-originalOriginPtsUs-(ref.mediaUs-liveOriginMediaUs);
  if(Math.abs(hostUs-device.hostUs)>3e6||Math.abs(delta)>60e6||Math.abs(ref.clientUs-map.sampledClientUs)>60e6||ref.callbackClientUs<ref.clientUs||ref.callbackClientUs-ref.clientUs>2e6)continue;
  const delayCorrectionUs=clip.delayCorrectionUs??0;
  if(!Number.isSafeInteger(delayCorrectionUs)||Math.abs(delayCorrectionUs)>2e6)return missing('试验校正无效或超过±2000ms');
  const uncorrectedFinishDeviceTimeUs=Math.round(device.deviceTimeUs+hostUs-device.hostUs+delta);
  const finishDeviceTimeUs=uncorrectedFinishDeviceTimeUs-delayCorrectionUs;
  if(finishDeviceTimeUs<start.deviceTimeUs){beforeStart??=missing('所选画面在起跑前，请移到起跑后的撞线画面',finishDeviceTimeUs);continue;}
  if(finishDeviceTimeUs>=86400e6)continue;
  const {map:_map,device:_device,...referenceFrame}=ref;
  return {finishDeviceTimeUs,uncorrectedFinishDeviceTimeUs,delayCorrectionUs,elapsedUs:finishDeviceTimeUs-start.deviceTimeUs,quality:'人工视频估算 · 待核验',
   reason:'USB延迟、相机链路及录像首帧对应未实测核验',
   evidence:{deviceClockId:device.id,referenceFrame,liveOriginMediaUs,originalOriginPtsUs,mapping:'preview-origin-estimate-v1',delayCorrectionUs}};
 }
 return beforeStart??missing('设备已重连、时钟过期或跨会话；保留截图，不能推算用时');
}
export function firstTimedFrameIndex(clip,times){
 if(!times.length)return 0;const origin=Math.round(times[0]*1e6),first=reviewTime(clip,origin,origin),start=clip?.view?.heat.start;
 if(first.elapsedUs!=null||first.finishDeviceTimeUs==null||!start)return 0;
 const target=times[0]+Math.max(0,start.deviceTimeUs-first.finishDeviceTimeUs)/1e6;
 let lo=0,hi=times.length;while(lo<hi){const mid=(lo+hi)>>1;if(times[mid]<target)lo=mid+1;else hi=mid;}
 for(let i=lo;i<Math.min(times.length,lo+240);i++)if(reviewTime(clip,Math.round(times[i]*1e6),origin).elapsedUs!=null)return i;
 return Math.min(lo,times.length-1);
}
