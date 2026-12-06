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
 const missing=reason=>({reason,quality:'时间对应待核验',finishDeviceTimeUs:undefined,elapsedUs:undefined,evidence:undefined}),start=clip?.view?.heat?.start,refs=clip?.timeReferences;
 if(!start)return missing('缺少本组 Timy3 起跑事件');
 if(!refs?.length)return missing('此录像没有采集时保存的计时器时间对应');
 if(!Number.isSafeInteger(framePtsUs)||!Number.isSafeInteger(originalOriginPtsUs)||framePtsUs<originalOriginPtsUs)return missing('请先选择有效视频帧');
 const liveOriginMediaUs=refs[0].mediaUs;
 const ordered=refs.filter(r=>r.device&&r.map&&r.samples?.length>=5).sort((a,b)=>Math.abs(framePtsUs-originalOriginPtsUs-(a.mediaUs-liveOriginMediaUs))-Math.abs(framePtsUs-originalOriginPtsUs-(b.mediaUs-liveOriginMediaUs)));
 for(const ref of ordered){
  const device=ref.device,map=ref.map,session=clip.view.heat.sessionId;
  if(!device.id||!['rvfc-captureTime','rvfc-presentationTime'].includes(ref.source)||ref.sessionId!==session||device.sessionId!==session||map.sessionId!==session||device.deviceId!==start.deviceId||device.connectionId!==start.connectionId||device.source!==start.source)continue;
  const hostUs=Math.round(ref.clientUs+map.offsetUs),delta=framePtsUs-originalOriginPtsUs-(ref.mediaUs-liveOriginMediaUs);
  if(Math.abs(hostUs-device.hostUs)>3e6||Math.abs(delta)>60e6||Math.abs(ref.clientUs-map.sampledClientUs)>60e6||ref.callbackClientUs<ref.clientUs||ref.callbackClientUs-ref.clientUs>2e6)continue;
  const finishDeviceTimeUs=Math.round(device.deviceTimeUs+hostUs-device.hostUs+delta);
  if(device.deviceTimeUs<start.deviceTimeUs||finishDeviceTimeUs<start.deviceTimeUs||finishDeviceTimeUs>=86400e6)continue;
  const {map:_map,device:_device,...referenceFrame}=ref;
  return {finishDeviceTimeUs,elapsedUs:finishDeviceTimeUs-start.deviceTimeUs,quality:'人工视频估算 · 待核验',
   reason:'USB延迟、相机链路及录像首帧对应未实测核验',
   evidence:{deviceClockId:device.id,referenceFrame,liveOriginMediaUs,originalOriginPtsUs,mapping:'preview-origin-estimate-v1'}};
 }
 return missing('设备已重连、时钟过期或跨会话；保留截图，不能推算用时');
}
