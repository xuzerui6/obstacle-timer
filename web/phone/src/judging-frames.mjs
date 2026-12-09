import {videoZeroTime} from './video-zero-time.mjs';

export function frameAt(pts, targetUs) {
 if(!pts?.length||!Number.isFinite(targetUs))return -1;
 let low=0,high=pts.length;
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
 const pts=timing?.frames?.framePtsUs;
 if(!pts?.length||!zero?.proof?.start||!Number.isSafeInteger(zero.startDeviceUs)||
    !Number.isSafeInteger(zero.deviceUs)||!Number.isSafeInteger(deviceUs)||deviceUs<=zero.startDeviceUs||
    !zero.timingEvidenceHash||timing.evidenceHash!==zero.timingEvidenceHash)return undefined;
 const target=zero.framePtsUs+deviceUs-zero.deviceUs;
 if(!Number.isSafeInteger(target)||target<zero.framePtsUs||target<pts[0]||target>pts.at(-1))return undefined;
 const nearest=pts[nearestFrame(pts,target)];
 if(Math.abs(nearest-target)>500_000||videoZeroTime(timing,zero,nearest/1e6).elapsedUs==null)return undefined;
 return nearest;
}
