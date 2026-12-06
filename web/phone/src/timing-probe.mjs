export function summarizeTimingProbe(samples,anchors=[]){
 const values=samples.map(s=>({rtt:(s.t4-s.t1)-(s.t3-s.t2),offset:((s.t2-s.t1)+(s.t3-s.t4))/2}))
  .filter(s=>Number.isFinite(s.rtt)&&Number.isFinite(s.offset)&&s.rtt>=0&&s.rtt<=2e6);
 const rtt=values.map(s=>s.rtt).sort((a,b)=>a-b),offsets=values.map(s=>s.offset);
 const usb=anchors.map(a=>a.hostUs-a.deviceTimeUs),same=anchors.every(a=>a.sessionId===anchors[0]?.sessionId&&a.connectionId===anchors[0]?.connectionId&&a.deviceId===anchors[0]?.deviceId);
 return {samples:values.length,minRttUs:rtt[0],p95RttUs:rtt.length?rtt[Math.ceil(rtt.length*.95)-1]:undefined,
  offsetSpreadUs:offsets.length?Math.max(...offsets)-Math.min(...offsets):undefined,
  usbSamples:anchors.length,usbMappingSpreadUs:same&&usb.length>=2?Math.max(...usb)-Math.min(...usb):undefined,
  clockDiscontinuity:!same,oneWayDelayUs:null,passes10ms:false,
  note:'往返延迟与映射波动只作诊断，不能测出单程固定延迟或证明10ms精度；未实测的校正保持0'};
}
