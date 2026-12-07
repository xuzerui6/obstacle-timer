const continuityCache=new WeakMap();
function continuity(frames){let cached=continuityCache.get(frames);if(cached)return cached;const times=frames.frameClientUs??[],broken=new Uint32Array(times.length);for(let i=1;i<times.length;i++)broken[i]=broken[i-1]+(!Number.isSafeInteger(times[i])||times[i]<=times[i-1]?1:0);continuityCache.set(frames,broken);return broken;}
function exactIndex(pts,target){let a=0,b=pts.length;while(a<b){const m=(a+b)>>1;if(pts[m]<target)a=m+1;else b=m;}return pts[a]===target?a:-1;}
// Frozen replay origin. Do not consult playback wall time, current USB readings,
// nominal FPS, or per-frame network maps after T0 has been stored by the server.
export function videoZeroTime(data,zero,seconds){
 const pts=data?.frames?.framePtsUs,target=Math.round(seconds*1e6);
 const result={index:null,ptsUs:null,relativeUs:null,deviceUs:null,elapsedUs:null,reason:''};
 const missing=reason=>({...result,reason});
 if(!Array.isArray(pts)||!pts.length||!Number.isSafeInteger(target)||target<pts[0])return missing('尚未定位到原片帧');
 let low=0,high=pts.length;while(low<high){const mid=(low+high)>>1;if(pts[mid]<=target)low=mid+1;else high=mid;}
 result.index=low-1;result.ptsUs=pts[result.index];
 if(!zero)return missing('请暂停选定基准画面，点击“设为片段0秒并载入电计时间”');
 result.relativeUs=result.ptsUs-zero.framePtsUs;
 if(result.relativeUs<0)return missing('所选帧在片段0秒之前，请重新选择片段基准');
 if(!Number.isSafeInteger(zero.deviceUs))return missing('片段基准电计时间待核验：'+zero.reason);
 const frames=data.frames,client=frames.frameClientUs?.[result.index],origin=exactIndex(pts,zero.framePtsUs),originClient=frames.frameClientUs?.[origin];
 if(!frames.cameraMappingVerified||frames.frameClientUs?.length!==pts.length||origin<0)return missing('原片帧时钟待核验');
 if(!Number.isSafeInteger(client)||!Number.isSafeInteger(originClient)||originClient<=0||client<originClient)return missing('片段采集时钟回拨，需人工核验');
 const broken=continuity(frames);if(broken[result.index]!==broken[origin])return missing('片段采集时钟回拨，需人工核验');
 if(data.alignment?.invalidFromClientUs!=null&&client>=data.alignment.invalidFromClientUs)return missing('片段跨越时钟中断，需人工核验');
 const deviceUs=zero.deviceUs+result.relativeUs;
 if(!Number.isSafeInteger(deviceUs)||deviceUs<0||deviceUs>=864e8)return missing('片段跨午夜，需人工核验');
 const elapsedUs=Number.isSafeInteger(zero.startDeviceUs)&&deviceUs>=zero.startDeviceUs?deviceUs-zero.startDeviceUs:null;
 return {...result,deviceUs,elapsedUs,reason:'固定基准T₀＋原片实际PTS差 · 软件对齐估算，未完成0.01秒精度验收'};
}
