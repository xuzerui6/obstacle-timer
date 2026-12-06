import {estimateClock} from './clock.mjs';
import {link} from './link';
import {patchClip} from './storage';
import {nowUs,type Clip,type FrameReference} from './types';

// Independent of BodyPix: recording timestamps continue when the model fails.
export class CaptureTimeline {
 private video?:HTMLVideoElement;private handle=0;private generation=0;private saved=Promise.resolve();
 start(video:HTMLVideoElement,clip:Clip){
  this.stop();const ticket=++this.generation;this.video=video;this.saved=Promise.resolve();clip.timeReferences=[];let last=-Infinity;
  const next=(_time:number,meta:VideoFrameCallbackMetadata)=>{
   if(ticket!==this.generation)return;this.handle=video.requestVideoFrameCallback(next);
   if(meta.mediaTime-last<2)return;last=meta.mediaTime;
   const extra=meta as VideoFrameCallbackMetadata&{captureTime?:number};
   const source=Number.isFinite(extra.captureTime)?'rvfc-captureTime':'rvfc-presentationTime';
   const clientUs=Math.round((source==='rvfc-captureTime'?extra.captureTime!:meta.presentationTime)*1000);
   const evidence=link.clockEvidence(clip.pageClockId),packet=link.snapshot().deviceClock;
   const samples=evidence.samples.filter(s=>Math.abs(s.t4-clientUs)<=30e6).slice(-20)
    .sort((a,b)=>((a.t4-a.t1)-(a.t3-a.t2))-((b.t4-b.t1)-(b.t3-b.t2))).slice(0,5);
   const ref:FrameReference={...evidence,samples,source,clientUs,mediaUs:Math.round(meta.mediaTime*1e6),callbackClientUs:nowUs()};
   try{ref.map=estimateClock(evidence.sessionId,samples);}catch{/* Save missing sync explicitly. */}
   if(packet?.sessionId===evidence.sessionId)ref.device=structuredClone(packet.reading);
   if(clip.timeReferences!.length<3600)clip.timeReferences!.push(ref);
   else clip.timeReferenceIssue='时间参考已达两小时上限，后续帧可能无法估算';
   const timeReferences=structuredClone(clip.timeReferences),issue=clip.timeReferenceIssue;
   this.saved=this.saved.then(()=>patchClip(clip.id,{timeReferences,timeReferenceIssue:issue})).catch(error=>{clip.timeReferenceIssue=`时间参考保存失败：${(error as Error).message}`;});
  };
  this.handle=video.requestVideoFrameCallback(next);
 }
 stop(){if(this.video)this.video.cancelVideoFrameCallback(this.handle);this.video=undefined;this.generation++;}
 async flush(){await this.saved;}
}
