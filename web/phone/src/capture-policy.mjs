export function captureConstraints(fps=120,purpose='record'){
 if(![120,60,30].includes(fps))throw new Error('请选择120、60或30fps');
 return {audio:false,video:{facingMode:{ideal:'environment'},width:{ideal:1280},height:{ideal:720},frameRate:purpose==='preview'?{ideal:fps,max:fps}:{exact:fps}}};
}
export function validateCaptureRate(settings,fps){
 if(!Number.isFinite(settings?.frameRate)||Math.abs(settings.frameRate-fps)>1)
  throw new Error(`请求${fps}fps，相机报告${settings?.frameRate??'未知'}fps；未开始录像，请明确选择其他模式或更换采集方式`);
}
export function recordingCadence(times,target=120){
 const gaps=times.slice(1).map((t,i)=>(t-times[i])*1000).filter(v=>Number.isFinite(v)&&v>0).sort((a,b)=>a-b);
 if(gaps.length<2)return {frames:times.length,target,verified:false,reason:'原片有效时间点不足'};
 const mean=(times.at(-1)-times[0])/(times.length-1),fps=1/mean,p95=gaps[Math.ceil(gaps.length*.95)-1],max=gaps.at(-1);
 const verified=Math.abs(fps-target)<=target*.02&&p95<=1000/target*1.2;
 return {frames:times.length,target,averageFps:fps,p95GapMs:p95,maxGapMs:max,verified,
  reason:verified?'原片帧间隔接近目标；不代表计时精度达标':'原片帧间隔未达到所选目标，保持待核验'};
}
