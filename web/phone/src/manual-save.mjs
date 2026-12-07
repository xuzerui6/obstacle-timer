export function manualBlockReason({recordingId,runner,seconds,seeking,paused,ready,width,height,pts,saving}){
 if(saving)return '正在保存人工判读，请稍候…';
 if(!recordingId)return '请先打开要复核的原片';
 if(!runner)return '此录像没有可选号码：请核对录像所属组次，或选择已关联比赛的原片';
 if(!Array.isArray(pts)||!pts.length)return '原片帧索引尚未收到或读取失败，请点“重新读取帧索引”';
 if(!ready||!width||!height)return '原片画面尚未解码完成，请稍候';
 if(!paused)return '请先暂停录像，再保存当前撞线帧';
 if(seeking||!Number.isFinite(seconds))return '正在定位所选帧，请等待画面更新';
 return '';
}
export function selectedNativePts(pts,seconds){
 if(!Array.isArray(pts)||!pts.length||!Number.isFinite(seconds))throw Error('原片帧索引尚未收到或画面未定位，不能保存空帧');
 const target=Math.round(seconds*1e6);let low=0,high=pts.length;
 while(low<high){const mid=(low+high)>>1;if(pts[mid]<=target)low=mid+1;else high=mid;}
 const value=pts[low-1];if(!Number.isSafeInteger(value)||value<0)throw Error('当前画面没有对应的原片帧，请重新定位');return value;
}
// Every stage, including canvas capture, is inside the same error boundary.
export async function saveManual({request,capture,keep,submit,acknowledge,onStage=(_text)=>{}}){
 let current=request,queued=false,receipt;
 try{
  if(!current){onStage('正在读取所选画面并生成截图…');current=await capture();}
  onStage('正在将截图保存到本机队列…');await keep(current);queued=true;
  onStage('正在提交电脑并等待保存确认…');receipt=await submit(current);
 }catch(error){return {request:current,queued,saved:false,error:error?.message??String(error)};}
 try{await acknowledge(current);}catch(error){return {request:current,queued:true,saved:true,receipt,cleanupError:error?.message??String(error)};}
 return {request:current,queued:false,saved:true,receipt};
}
