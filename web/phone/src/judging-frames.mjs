import {nativePlaybackTime} from './native-playback-time.mjs';

export function frameAt(pts, targetUs, count = pts?.length) {
 if(!pts?.length||!Number.isFinite(targetUs))return -1;
 let low=0,high=count;
 while(low<high){
  const mid=(low+high)>>1;
  if(pts[mid]<=targetUs)low=mid+1;else high=mid;
 }
 return low-1;
}

function nearestFrame(pts,targetUs) {
 const index=frameAt(pts,targetUs);
 if(index<0)return 0;
 return index+1<pts.length&&pts[index+1]-targetUs<targetUs-pts[index]?index+1:index;
}

export function stepFrame(pts, currentPts, delta, unit) {
 const index=frameAt(pts,currentPts);
 if(index<0)return undefined;
 return pts[unit==='frames'?Math.max(0,Math.min(pts.length-1,index+delta)):
  nearestFrame(pts,currentPts+delta*1e6)];
}

export function presentedFrame(pts, mediaTime) {
 if(!pts?.length||!Number.isFinite(mediaTime))return undefined;
 const us=Math.round(mediaTime*1e6),nearest=pts[nearestFrame(pts,us)];
 // Match the small rounding tolerance used by the native MP4 decoder.
 return Math.abs(nearest-us)<=2?nearest:undefined;
}

export function framePresentation() {
 let generation=0, expectedPts, presentedTime;
 return {
  get generation(){return generation;},
  get expectedPts(){return expectedPts;},
  reset(targetPts){expectedPts=targetPts;presentedTime=undefined;return ++generation;},
  present(callbackGeneration,mediaTime){if(callbackGeneration===generation)presentedTime=mediaTime;},
  savePts(pts,positionSeconds){
   const presented=presentedFrame(pts,presentedTime);
   if(presented===undefined||expectedPts!==undefined&&presented!==expectedPts)return undefined;
   const positionUs=Math.round(positionSeconds*1e6),index=frameAt(pts,positionUs+2);
   return pts[index]===presented?presented:undefined;
  }
 };
}

export function photocellFrame(timing,zero,deviceUs) {
 return photocellLocation(timing,zero,deviceUs).ptsUs;
}

const navigationPrefixes=new WeakMap();
function navigationPrefix(frames){
 if(!frames?.cameraMappingVerified||!Array.isArray(frames.framePtsUs)||frames.framePtsUs.length!==frames.frameClientUs?.length)return 0;
 if(navigationPrefixes.has(frames))return navigationPrefixes.get(frames);
 const p=frames.framePtsUs,c=frames.frameClientUs;let n=0;
 while(n<p.length&&Number.isSafeInteger(p[n])&&p[n]>=0&&Number.isSafeInteger(c[n])&&c[n]>0&&
       (!n||p[n]>p[n-1]&&c[n]>c[n-1]))n++;
 navigationPrefixes.set(frames,n);return n;
}

// Read-only navigation. It never creates/replaces T0, adopts a score, or turns
// an approximate network/USB clock into certified timing evidence.
export function photocellLocation(timing,zero,deviceUs,currentStartEventId){
 const missing=reason=>({ptsUs:undefined,reason,method:'',beforeZero:false}),f=timing?.frames,a=timing?.alignment;
 if(!Number.isSafeInteger(deviceUs))return missing('请先在现场计时页，把光电门备份记录匹配给当前选手。');
 let n=navigationPrefix(f);if(!n)return missing('这段原片缺少有效的逐帧时间记录，请先重新读取录像时间。');
 const pts=f.framePtsUs,clients=f.frameClientUs;
 if(Number.isSafeInteger(a?.invalidFromClientUs))n=Math.min(n,frameAt(clients,a.invalidFromClientUs-1,n)+1);
 if(!n)return missing('这段录像的时间连接已中断，无法按光电时间定位。');
 const validPts=pts.slice(0,n),validClients=clients.slice(0,n);
 const validTiming={...timing,frames:{...f,framePtsUs:validPts,frameClientUs:validClients}};
 const start=zero?.proof?.start??a?.start,startUs=zero?.startDeviceUs??start?.deviceTimeUs;
 const fixed=Number.isSafeInteger(zero?.deviceUs);
 if((!fixed||currentStartEventId!==undefined)&&(!currentStartEventId||start?.eventId!==currentStartEventId))
  return missing('本组起跑已改变，请重新打开录像核对。');
 if(!start||!Number.isSafeInteger(startUs)||deviceUs<=startUs)return missing('缺少同组起跑时间，或备份终点早于起跑，请先核对记录。');
 if(fixed){
  if(!zero.timingEvidenceHash||timing.evidenceHash!==zero.timingEvidenceHash)return missing('开始画面的时间依据已更新，请重新读取录像时间并核对。');
  const origin=frameAt(validPts,zero.framePtsUs),target=zero.framePtsUs+deviceUs-zero.deviceUs;
  if(origin<0||pts[origin]!==zero.framePtsUs||origin>=n)return missing('开始画面的时间连接无效，请重新核对开始画面。');
  if(!Number.isSafeInteger(target)||target<pts[0]||target>pts[n-1])return missing('光电时间不在这段录像内，请选择同组的其他原片。');
  const index=nearestFrame(validPts,target);
  if(Math.abs(pts[index]-target)>500_000)return missing('光电时间附近缺少连续画面，请手动核对。');
  return {ptsUs:pts[index],method:'fixed-zero',beforeZero:pts[index]<zero.framePtsUs,reason:''};
 }
 // Before the judge saves an origin, locate through the original phone↔PC
 // maps and matching Timy USB anchors. Use real frame clocks, never FPS.
 const maps=(a?.maps??[]).filter(m=>m.sessionId===a.sessionId&&
  (!a.clockEpoch||m.clockEpoch===a.clockEpoch&&(a.invalidFromClientUs==null||m.sampledClientUs<a.invalidFromClientUs))&&m.samples?.length>=5&&Number.isFinite(m.offsetUs)&&
  m.rttUs>=0&&m.rttUs<=1e5&&m.jitterUs>=0&&m.jitterUs<=2e4&&
  (m.algorithm==null||m.algorithm==='auto-clock-offset-drift-v1'&&Number.isFinite(m.driftPpm)&&Math.abs(m.driftPpm)<=200));
 const limit=a?.version>=2?1e7:3e6;
 const anchors=(a?.anchors??[]).filter(c=>c.sessionId===a.sessionId&&c.deviceId===start.deviceId&&c.connectionId===start.connectionId&&
  c.source===start.source&&c.hostUs>0&&c.deviceTimeUs>=0&&c.deviceTimeUs<864e8&&Math.abs(c.deviceTimeUs-deviceUs)<=limit);
 let best, outside=false;
 for(const anchor of anchors){
  const host=anchor.hostUs+deviceUs-anchor.deviceTimeUs;
  let client,closest=Infinity;
  for(const m of maps){
   const rate=m.algorithm==='auto-clock-offset-drift-v1'?m.driftPpm/1e6:0;
   const proposed=m.sampledClientUs+(host-m.sampledClientUs-m.offsetUs)/(1+rate),distance=Math.abs(proposed-m.sampledClientUs);
   if(Number.isFinite(proposed)&&distance<=5e6&&distance<closest){client=proposed;closest=distance;}
  }
  if(client==null)continue;
  if(client<clients[0]||client>clients[n-1]){outside=true;continue;}
  let target=pts[nearestFrame(validClients,client)];
  for(let pass=0;pass<2;pass++){
   const time=nativePlaybackTime(validTiming,target/1e6);if(time.deviceUs==null)break;
   const difference=deviceUs-time.deviceUs,proposed=target+difference;
   if(proposed<pts[0]||proposed>pts[n-1]){outside=true;break;}
   const next=pts[nearestFrame(validPts,proposed)];
   if(Math.abs(next-proposed)>500_000)break;
   const verified=nativePlaybackTime(validTiming,next/1e6);if(verified.deviceUs==null)break;
   const error=Math.abs(verified.deviceUs-deviceUs);
   if(error<=500_000&&(!best||error<best.error))best={ptsUs:next,error,method:'archived-clock',beforeZero:false,reason:''};
   target=next;
  }
 }
 return best??missing(outside?'光电时间不在这段录像内，请选择同组的其他原片。':'光电时间附近缺少可用的录像对时记录，请手动选择撞线画面。');
}

export function finishReference(member) {
 const manual = Number.isSafeInteger(member?.manualStopDeviceUs);
 const optical = Number.isSafeInteger(member?.photocellDeviceUs);
 if (manual === optical) return {label:'光电 / STOP 定位', reason:manual
  ? '终点记录来源冲突，请核对匹配。'
  : member?.photocellBlockReason || '请先在现场计时页，将光电门或手动 STOP 记录匹配给当前选手。'};
 return manual
  ? {label:'手动 STOP 定位', deviceUs:member.manualStopDeviceUs, manual:true}
  : {label:'光电定位', deviceUs:member.photocellDeviceUs, manual:false};
}

// Use actual presentation timestamps. A long interval needs visual review
// even when the clock evidence for the selected frame is valid.
export function adjacentFrameGap(pts,i,fps) {
 if(!Number.isFinite(fps)||fps<=0||!Number.isInteger(i)||i<0||!pts||i>=pts.length)return '';
 const before=i>0?pts[i]-pts[i-1]:0;
 const after=i+1<pts.length?pts[i+1]-pts[i]:0;
 const gap=Math.max(before,after);
 if(!Number.isFinite(gap)||gap<=1_500_000/fps)return '';
 return (before>=after?'前':'后')+'帧间隔 '+(gap/1000).toFixed(1)+' ms';
}
