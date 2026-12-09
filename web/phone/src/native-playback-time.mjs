// Display only: replay the recording's own frame clock and frozen mapping.
// Never use current sync, nominal FPS, playback speed, or message arrival time.
export function nativePlaybackTime(data,seconds){
 const missing=reason=>({reason,index:null,ptsUs:null,deviceUs:null,elapsedUs:null});
 const f=data?.frames,a=data?.alignment,pts=f?.framePtsUs,times=f?.frameClientUs;
 if(!f?.cameraMappingVerified||!Array.isArray(pts)||!pts.length||pts.length!==times?.length||!a)return missing('此原片没有已核验的帧时钟或时间记录');
 const target=Math.round(seconds*1e6);if(!Number.isSafeInteger(target)||target<pts[0])return missing('尚未定位到原片帧');
 let low=0,high=pts.length;while(low<high){const mid=(low+high)>>1;if(pts[mid]<=target)low=mid+1;else high=mid;}const index=Math.max(0,low-1),client=times[index];
 if(!Number.isSafeInteger(client)||client<=0||a.invalidFromClientUs!=null&&client>=a.invalidFromClientUs)return missing(a.invalidReason??'录像时钟会话已中断');
 const maps=(a.maps??[]).filter(m=>m.sessionId===a.sessionId&&(!a.clockEpoch||m.clockEpoch===a.clockEpoch&&(a.invalidFromClientUs==null||m.sampledClientUs<a.invalidFromClientUs))&&m.samples?.length>=5&&Math.abs(client-m.sampledClientUs)<=5e6&&Number.isFinite(m.offsetUs)&&m.rttUs>=0&&m.rttUs<=1e5&&m.jitterUs>=0&&m.jitterUs<=2e4);
 maps.sort((x,y)=>Math.abs(client-x.sampledClientUs)-Math.abs(client-y.sampledClientUs));const map=maps[0];if(!map)return missing('所选帧附近缺少有效同步记录');
 if(map.algorithm!=null&&(map.algorithm!=='auto-clock-offset-drift-v1'||!Number.isFinite(map.driftPpm)||Math.abs(map.driftPpm)>200))return missing('自动对时记录无效，需重新核验');
 const offset=map.offsetUs+(map.algorithm==='auto-clock-offset-drift-v1'?map.driftPpm/1e6*(client-map.sampledClientUs):0);
 const host=Math.round(client+offset),start=a.start;
 const anchors=(a.anchors??[]).filter(c=>c.sessionId===a.sessionId&&c.hostUs>0&&c.deviceTimeUs>=0&&c.deviceTimeUs<864e8&&Math.abs(host-c.hostUs)<=(a.version>=2?1e7:3e6)&&(!start||c.connectionId===start.connectionId&&c.deviceId===start.deviceId&&c.source===start.source));
 anchors.sort((x,y)=>a.version>=2?(x.hostUs-x.deviceTimeUs)-(y.hostUs-y.deviceTimeUs):Math.abs(host-x.hostUs)-Math.abs(host-y.hostUs));const anchor=anchors[0];if(!anchor)return missing('所选帧附近缺少同连接USB时间锚点');
 const deviceUs=Math.round(anchor.deviceTimeUs+host-anchor.hostUs-(a.delayCorrectionUs??0));
 if(!Number.isSafeInteger(deviceUs)||deviceUs<0||deviceUs>=864e8||start&&anchor.hostUs>=start.hostUs&&anchor.deviceTimeUs<start.deviceTimeUs)return missing('设备回拨或跨午夜，需人工核验');
 return {index,ptsUs:pts[index],deviceUs,elapsedUs:start&&deviceUs>=start.deviceTimeUs?deviceUs-start.deviceTimeUs:null,reason:'录像时钟映射估算 · 未完成端到端精度验收'};
}
export function deviceTimeText(us){if(us==null)return '待核验';return `${String(Math.floor(us/36e8)).padStart(2,'0')}:${String(Math.floor(us/6e7)%60).padStart(2,'0')}:${String(Math.floor(us/1e6)%60).padStart(2,'0')}.${String(Math.floor(us%1e6/1000)).padStart(3,'0')}`;}
