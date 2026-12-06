// Browser timestamps must be in this page's performance.now() domain. Some
// implementations expose captureTime=0 or a timestamp from another epoch.
export function selectFrameClock(meta,callbackClientUs){
 const plausible=us=>Number.isFinite(us)&&us>0&&us<=callbackClientUs&&callbackClientUs-us<=2e6;
 const captureUs=Number.isFinite(meta.captureTime)?Math.round(meta.captureTime*1000):undefined;
 const presentationUs=Number.isFinite(meta.presentationTime)?Math.round(meta.presentationTime*1000):undefined;
 if(plausible(captureUs))return {source:'rvfc-captureTime',clientUs:Number(captureUs),callbackClientUs,rawCaptureUs:captureUs,rawPresentationUs:presentationUs};
 if(plausible(presentationUs))return {source:'rvfc-presentationTime',clientUs:Number(presentationUs),callbackClientUs,rawCaptureUs:captureUs,rawPresentationUs:presentationUs,clockIssue:captureUs==null?'':'采集时间字段不在页面时钟内，已改用呈现时间'};
 return {source:'rvfc-callback-estimate',clientUs:callbackClientUs,callbackClientUs,rawCaptureUs:captureUs,rawPresentationUs:presentationUs,clockIssue:'浏览器未提供可用帧时钟，使用回调时间估算（待核验）'};
}
