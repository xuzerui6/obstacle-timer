import {videoZeroTime} from './video-zero-time.mjs';
import {nativePlaybackTime} from './native-playback-time.mjs';
// Only a display preview may use archived per-frame mapping before an explicit zero.
// Saving/adoption continues to require a server-frozen zero; never bypass a pending zero.
export function replayDisplayTime(data,zero,seconds){
 if(zero)return {...videoZeroTime(data,zero,seconds),previewOnly:false};
 const time=nativePlaybackTime(data,seconds);
 let reason=time.reason+'；尚未固定片段0秒，仅作历史时间预览';
 if(time.deviceUs!=null&&time.elapsedUs==null)reason+=data?.alignment?.start?'；所选画面在本组起跑前':'；未关联本组起跑，无法显示本组用时';
 return {...time,relativeUs:null,previewOnly:true,reason};
}
