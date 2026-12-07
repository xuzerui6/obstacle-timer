import {drawUpright,displayRotation} from './video-orientation.mjs';
// Monotonic-clock diagnostics, never a timing correction or official result.
export function latencyParts(header,receivedUs,decodedUs,drawnUs,localMap){
 const interval=(a,b)=>Number.isFinite(a)&&Number.isFinite(b)&&a>=b&&a-b<=10e6?a-b:null;
 const localUs=interval(drawnUs,receivedUs),decodeUs=interval(decodedUs,receivedUs),drawUs=interval(drawnUs,decodedUs);
 const base={localUs,decodeUs,drawUs,totalUs:null,captureUs:null,phoneQueueUs:null,wireUs:null,computerUs:null,syncSpreadUs:null,encoderMode:header?.encoderMode};
 if(!header)return base;
 base.captureUs=interval(header.encodedClientUs,header.clientUs);base.phoneQueueUs=interval(header.sentClientUs,header.encodedClientUs);
 if(!header.frameClockVerified||!localMap||header.clockSessionId!==header.hostSessionId||localMap.sessionId!==header.hostSessionId||
   interval(drawnUs,localMap.sampledUs)==null||drawnUs-localMap.sampledUs>5e6||
   !Number.isFinite(header.clockOffsetUs)||!(header.clockRttUs>=0&&header.clockRttUs<=1e5)||!(header.clockJitterUs>=0&&header.clockJitterUs<=2e4)||
   !(header.sentClientUs>=header.clockSampledClientUs&&header.sentClientUs-header.clockSampledClientUs<=5e6))return base;
 const hostDraw=drawnUs+localMap.offsetUs,captureHost=header.clientUs+header.clockOffsetUs;
 base.totalUs=interval(hostDraw,captureHost);base.wireUs=interval(header.hostReceivedUs,header.sentClientUs+header.clockOffsetUs);
 base.computerUs=interval(hostDraw,header.hostReceivedUs);base.syncSpreadUs=(header.clockRttUs+localMap.rttUs)/2+header.clockJitterUs;
 return base;
}
// One pending display frame. Resizing a canvas on every draw reallocates its
// backing store and synchronizes the GPU; only actual format changes resize it.
export class LatestFramePainter {
 constructor(canvas,context,onDraw=()=>{},rotationOverride=()=> 'auto'){this.canvas=canvas;this.context=context;this.onDraw=onDraw;this.rotationOverride=rotationOverride;this.replaced=0;}
 offer(frame,meta){if(this.pending){this.pending.frame.close();this.replaced++;}this.pending={frame,meta};}
 paint(){if(!this.pending)return false;const {frame,meta}=this.pending;this.pending=undefined;
  try{const rotation=displayRotation(meta?.header?.rotationDegrees??0,this.rotationOverride());drawUpright(this.canvas,this.context,frame,rotation);
   this.canvas.dataset&&(this.canvas.dataset.rotation=String(rotation));this.onDraw(meta);return true;
  }finally{frame.close();}
 }
 clear(){this.pending?.frame.close();this.pending=undefined;}
}
